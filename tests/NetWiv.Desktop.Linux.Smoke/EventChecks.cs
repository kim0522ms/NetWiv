using System.Text;
using System.Threading.Channels;
using NetWiv.Desktop;
using NetWiv.Desktop.Bindings;
using NetWiv.Desktop.Linux;

internal static class EventChecks
{
    internal static void Run()
    {
        var backend = new LinuxDesktopBackend();
        var builder = DesktopApplication.CreateBuilder(backend);
        builder.ExitOnLastWindowClose = false;
        var bindings = new DesktopGuestBindings(new()
        {
            ApplicationEventSources = ["events-main"],
            WindowAccess = new Dictionary<string, IReadOnlyCollection<string>> { ["events-main"] = ["events-selected"] }
        });
        bindings.Register(builder.Endpoints); builder.Lifecycles.Add(bindings);
        var reports = Channel.CreateBounded<string>(64);
        builder.Endpoints.Add("event-report", SmokeJson.Default.String, SmokeJson.Default.String, (value, _, _) =>
        {
            if (!reports.Writer.TryWrite(value)) throw new InvalidOperationException("Unexpected event report overflow.");
            return ValueTask.FromResult(value);
        });
        foreach (var endpoint in new[] { "event-report", "desktop.app.info", "desktop.events.listen", "desktop.events.emit" }) builder.Permissions.AllowLocal(endpoint);
        using var app = builder.Build();
        Task? work = null;
        app.Run(session => { work = CheckAsync(session); return new ValueTask(work); });
        (work ?? throw new InvalidOperationException("The event fixture did not start.")).GetAwaiter().GetResult();
        if (!backend.IsNativeStateReleased || LinuxWindow.CallbackRootCount != 0)
            throw new InvalidOperationException("Guest event disposal retained native owners.");
        Console.WriteLine("PASS: actual SDK event listen/once/App-window-WebView routes, explicit unlisten and navigation/close disposal");

        async Task CheckAsync(DesktopSession session)
        {
            try
            {
                var main = await session.CreateWindowAsync(new() { Id = "events-main", Visible = false }, Options("main"));
                await ReadReports("main:ready");
                var child = await main.CreateWebViewAsync("events-child", Options("child"), new(0, 0, 240, 180));
                await ReadReports("child:ready");
                var selected = await session.CreateWindowAsync(new() { Id = "events-selected", Visible = false }, Options("selected"));
                await ReadReports("selected:ready");
                var foreign = await session.CreateWindowAsync(new() { Id = "events-foreign", Visible = false }, Options("foreign"));
                await ReadReports("foreign:ready");
                await main.WebView.EvaluateAsync(EmitScript);
                await ReadReports("main:once", "main:helper", "main:unlisten", "main:Window:window", "child:Window:window",
                    "selected:Window:selected", "child:WebView:view", "main:App:app", "child:App:app", "selected:App:app", "main:sent");
                await child.NavigateAsync(new Uri(session.LocalAssetBase, "event-after.html"));
                await ReadReports("child:after");
                await main.WebView.EvaluateAsync(AfterScript);
                await ReadReports("main:Window:after", "main:App:after", "selected:App:after", "main:after-sent");
                await selected.CloseAsync();
                await main.WebView.EvaluateAsync(FinalScript);
                await ReadReports("main:disposed");
                await foreign.CloseAsync(); await main.CloseAsync();
                if (reports.Reader.TryRead(out var unexpected)) throw new InvalidOperationException("Unexpected native event recipient: " + unexpected);
            }
            finally { await session.StopAsync(); }
        }
        async Task ReadReports(params string[] expected)
        {
            var remaining = expected.ToHashSet(StringComparer.Ordinal);
            for (var index = 0; index < expected.Length; index++)
            {
                var actual = await reports.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));
                if (!remaining.Remove(actual)) throw new InvalidOperationException("Guest event assertion: " + actual);
            }
        }
    }
    private static WebViewOptions Options(string name) => new()
    {
        LocalPath = name + ".html",
        ResourceHandler = (request, _) =>
        {
            if (request.Uri.AbsolutePath == "/netwiv-desktop.js") return ValueTask.FromResult(new ResourceResponse(200, "text/javascript", Fixtures.Sdk));
            if (Fixtures.Modules.TryGetValue(request.Uri.AbsolutePath, out var module)) return ValueTask.FromResult(new ResourceResponse(200, "text/javascript", module));
            var body = request.Uri.AbsolutePath == "/event-after.html" ? "await report('child:after');" : """
                const listeners=[];actual.eventFixture={api,client,createDesktopApi,report,listeners};
                for(const scope of ['Window','WebView','App']){
                  const sub=api.events.listen('route',{scope});await sub.ready;listeners.push(sub);
                  void(async()=>{try{for await(const event of sub){
                    const expectedWindow='events-'+(name==='child'?'main':name);
                    if(event.name!=='route'||event.target.kind!==scope
                      ||(scope==='Window'&&event.target.windowId!==expectedWindow)
                      ||(scope==='WebView'&&event.target.webViewId!=='events-child')
                      ||event.payload.text!=='synthetic 한국어'||event.payload.values.join(',')!=='0,255')throw'event fidelity/route';
                    await report(name+':'+scope+':'+event.payload.marker);
                  }}catch(error){await report('FAIL:'+String(error));}})();
                }await report(name+':ready');
                """;
            var html = "<!doctype html><meta charset=utf-8><title>Owned event fixture</title><script type=module>"
                + "import {connectDesktopClient,defineEndpoint,createDesktopApi} from '/netwiv-desktop.js';"
                + "const actual=window,client=await connectDesktopClient(),api=createDesktopApi(client),name='" + name + "';"
                + "const report=value=>client.invoke(defineEndpoint('event-report'),value);try{" + body + "}catch(error){await report('FAIL:'+String(error));}</script>";
            return ValueTask.FromResult(new ResourceResponse(200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(html)));
        }
    };
    private const string EmitScript = """
        void(async()=>{const{api,client,createDesktopApi,report}=this.eventFixture;try{
          const once=api.events.listen('one',{scope:'Window',once:true});await once.ready;
          if((await api.events.emit('one',{value:1})).delivered!==1)throw'once initial count';
          if((await api.events.emit('one',{value:2})).delivered!==0)throw'once retired too late';
          const item=await once.next();if(item.done||item.value.payload.value!==1||item.value.target.windowId!=='events-main')throw'once item';
          if(!(await once.next()).done)throw'once remained open';await once.unsubscribe();await report('main:once');
          // once returns the event promise. Observe its own registration before the first emit.
          let registered;
          const ready=new Promise(resolve=>{registered=resolve;});
          const observed=createDesktopApi({async *stream(...args){
            for await(const frame of client.stream(...args)){
              if(frame.kind==='Ready')registered();
              yield frame;
            }
          }});
          const helper=observed.events.once('helper',{scope:'Window'});
          await Promise.race([ready,helper]);
          if((await api.events.emit('helper',{value:'helper'})).delivered!==1||(await helper).payload.value!=='helper')throw'once helper';
          if((await api.events.emit('helper',{})).delivered!==0)throw'helper remained registered';await report('main:helper');
          const retired=api.events.listen('retired',{scope:'Window'});await retired.ready;await retired.unsubscribe();
          if(!(await retired.next()).done)throw'unsubscribe did not close local iteration';
          let removed=false;for(let turn=0;turn<64;turn++){if((await api.events.emit('retired',{})).delivered===0){removed=true;break;}await api.app.info();}
          if(!removed)throw'native unlisten cleanup did not finish';await report('main:unlisten');
          const payload=marker=>({marker,text:'synthetic 한국어',values:[0,255]});
          if((await api.events.emit('route',payload('window'),{kind:'Window'})).delivered!==2)throw'window recipients';
          if((await api.events.emit('route',payload('selected'),{kind:'Window',windowId:'events-selected'})).delivered!==1)throw'selected window recipients';
          if((await api.events.emit('route',payload('view'),{kind:'WebView',webViewId:'events-child'})).delivered!==1)throw'view recipients';
          if((await api.events.emit('route',payload('app'),{kind:'App'})).delivered!==3)throw'app recipient permission';
          let denied=false;try{await api.events.emit('route',{}, {kind:'Window',windowId:'events-foreign'});}catch{denied=true;}
          if(!denied)throw'foreign target accepted';await report('main:sent');
        }catch(error){await report('FAIL:'+String(error));}})();
        """;
    private const string AfterScript = """
        void(async()=>{const{api,report}=this.eventFixture;try{
          const payload={marker:'after',text:'synthetic 한국어',values:[0,255]};
          if((await api.events.emit('route',payload,{kind:'WebView',webViewId:'events-child'})).delivered!==0)throw'revoked document received event';
          if((await api.events.emit('route',payload,{kind:'Window'})).delivered!==1)throw'old child window subscription';
          if((await api.events.emit('route',payload,{kind:'App'})).delivered!==2)throw'old child app subscription';
          await report('main:after-sent');
        }catch(error){await report('FAIL:'+String(error));}})();
        """;
    private const string FinalScript = """
        void(async()=>{const{api,report,listeners}=this.eventFixture;try{
          const once=api.events.listen('closed',{scope:'App'});await once.ready;await once.unsubscribe();
          for(const listener of listeners)await listener.unsubscribe();
          let removed=false;for(let turn=0;turn<64;turn++){
            const windowCount=(await api.events.emit('route',{}, {kind:'Window'})).delivered;
            const appCount=(await api.events.emit('route',{}, {kind:'App'})).delivered;
            if(windowCount===0&&appCount===0){removed=true;break;}await api.app.info();
          }if(!removed)throw'closed document or explicit listeners remained';await report('main:disposed');
        }catch(error){await report('FAIL:'+String(error));}})();
        """;
}
