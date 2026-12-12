using System.Text;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using NetWiv.Desktop;
using NetWiv.Desktop.Bindings;
using NetWiv.Desktop.Windows;

internal sealed record HostMarker(string Marker);
[JsonSerializable(typeof(HostMarker))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal sealed partial class EventJson : JsonSerializerContext;

internal static partial class Program
{
    private static void RunEventScenario()
    {
        var reports = Channel.CreateUnbounded<string>();
        var bindings = new DesktopGuestBindings(new DesktopBindingOptions { ApplicationEventSources = ["events-main"] });
        var builder = DesktopApplication.CreateBuilder(new WindowsDesktopBackend());
        bindings.Register(builder.Endpoints);
        builder.Lifecycles.Add(bindings);
        builder.Endpoints.Add("event-report", SmokeJson.Default.String, SmokeJson.Default.String, (value, _, _) =>
        { reports.Writer.TryWrite(value); return ValueTask.FromResult(value); });
        foreach (string endpoint in new[] { "event-report", "desktop.events.listen", "desktop.events.emit" }) builder.Permissions.AllowLocal(endpoint);
        using DesktopApplication app = builder.Build();
        app.Run(async session =>
        {
            try
            {
                DesktopWindow main = await session.CreateWindowAsync(new WindowOptions { Id = "events-main", Visible = false }, EventOptions("main"));
                await ReadInputReport(reports.Reader, "main:ready");
                DesktopWebView child = await main.CreateWebViewAsync("events-child", EventOptions("child"), new LogicalRect(0, 0, 240, 180));
                await ReadInputReport(reports.Reader, "child:ready");
                DesktopWindow foreign = await session.CreateWindowAsync(new WindowOptions { Id = "events-foreign", Visible = false }, EventOptions("foreign"));
                await ReadInputReport(reports.Reader, "foreign:ready");
                var dispatched = await bindings.EmitAsync("route", new HostMarker("typed"), EventJson.Default.HostMarker,
                    new EventTarget { Kind = EventTargetKind.Window, WindowId = main.Id });
                if (dispatched.Delivered != 2) throw new InvalidOperationException("Typed host event escaped its window.");
                await ReadEventReports(reports.Reader, ["main:Window:typed", "child:Window:typed"]);
                await main.WebView.EvaluateAsync(EventEmitScript);
                await ReadEventReports(reports.Reader, ["main:Window:window", "child:Window:window", "child:WebView:view", "main:App:app", "child:App:app", "main:once", "main:sent"]);
                await child.NavigateAsync(new Uri(session.LocalAssetBase, "event-after.html"));
                await ReadInputReport(reports.Reader, "child:after");
                await main.WebView.EvaluateAsync(EventAfterScript);
                await ReadEventReports(reports.Reader, ["main:Window:after", "main:App:after", "main:after-sent"]);
                await foreign.CloseAsync();
                await main.CloseAsync();
            }
            finally { await session.StopAsync(); }
        });
    }

    private static WebViewOptions EventOptions(string name) => new()
    {
        LocalPath = name + ".html",
        ResourceHandler = (request, _) =>
        {
            if (FrontendAssets.TryGetValue(request.Uri.AbsolutePath, out byte[]? module))
                return ValueTask.FromResult(new ResourceResponse(200, "text/javascript", module));
            string body = request.Uri.AbsolutePath == "/event-after.html" ? "await report('child:after');"
                : "globalThis.eventFixture={api,report}; for(const scope of ['Window','WebView','App']){"
                    + "const sub=api.events.listen('route',{scope}); await sub.ready; void(async()=>{try{for await(const event of sub){"
                    + "if(event.target.kind!==scope || (scope==='Window'&&event.target.windowId!=='events-'+(name==='child'?'main':name))"
                    + "||(scope==='WebView'&&event.target.webViewId!=='events-child')) throw 'target metadata';"
                    + "await report(name+':'+scope+':'+event.payload.marker);}}catch(error){await report('FAIL:'+String(error));}})();}"
                    + "await report(name+':ready');";
            string html = "<!doctype html><title>Owned event fixture</title><script type=module>"
                + "import {connectDesktopClient,defineEndpoint,createDesktopApi} from '/netwiv-desktop.js';"
                + "const client=await connectDesktopClient(),api=createDesktopApi(client); const name='" + name + "';"
                + "const report=value=>client.invoke(defineEndpoint('event-report'),value);try{" + body
                + "}catch(error){await report('FAIL:'+String(error));}</script>";
            return ValueTask.FromResult(new ResourceResponse(200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(html)));
        }
    };

    private static async Task ReadEventReports(ChannelReader<string> reports, string[] values)
    {
        var remaining = new HashSet<string>(values, StringComparer.Ordinal);
        for (int index = 0; index < values.Length; index++)
        {
            string actual = await reports.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));
            if (!remaining.Remove(actual)) throw new InvalidOperationException("Native event guest assertion: " + actual);
        }
    }

    private const string EventEmitScript = """
        void(async()=>{const{api,report}=globalThis.eventFixture;try{
          const once=api.events.listen('one',{scope:'Window',once:true});await once.ready;
          if((await api.events.emit('one',{value:1})).delivered!==1)throw'once initial count';
          if((await api.events.emit('one',{value:2})).delivered!==0)throw'once retired too late';
          const item=await once.next();if(item.done||item.value.payload.value!==1||item.value.target.windowId!=='events-main')throw'once item';
          if(!(await once.next()).done)throw'once remained open';await once.unsubscribe();await report('main:once');
          if((await api.events.emit('route',{marker:'window'},{kind:'Window'})).delivered!==2)throw'window recipients';
          if((await api.events.emit('route',{marker:'view'},{kind:'WebView',webViewId:'events-child'})).delivered!==1)throw'view recipients';
          if((await api.events.emit('route',{marker:'app'},{kind:'App'})).delivered!==2)throw'app recipient permission';
          let denied=false;try{await api.events.emit('route',{}, {kind:'Window',windowId:'events-foreign'});}catch{denied=true;}
          if(!denied)throw'foreign target accepted';await report('main:sent');
        }catch(error){await report('FAIL:'+String(error));}})();
        """;

    private const string EventAfterScript = """
        void(async()=>{const{api,report}=globalThis.eventFixture;try{
          if((await api.events.emit('route',{marker:'after'},{kind:'WebView',webViewId:'events-child'})).delivered!==0)throw'revoked document received event';
          if((await api.events.emit('route',{marker:'after'},{kind:'Window'})).delivered!==1)throw'old child window subscription';
          if((await api.events.emit('route',{marker:'after'},{kind:'App'})).delivered!==1)throw'old child app subscription';
          await report('main:after-sent');
        }catch(error){await report('FAIL:'+String(error));}})();
        """;
}
