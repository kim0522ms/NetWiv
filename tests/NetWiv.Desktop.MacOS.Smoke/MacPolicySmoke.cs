using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using NetWiv.Desktop;
using NetWiv.Desktop.MacOS;

internal static class MacPolicySmoke
{
    internal static int Run()
    {
        var builder = DesktopApplication.CreateBuilder(new MacOSDesktopBackend());
        builder.ExitOnLastWindowClose = false;
        var reports = Channel.CreateBounded<string>(8);
        var heldEntered = Signal();
        var heldCancelled = Signal();
        var releasePolicy = Signal();
        var heldFinished = Signal();
        var unaryPolicies = 0;
        var rewrittenHandlers = 0;
        var deniedPolicies = 0;
        var grantBypassPolicies = 0;
        var blockedProducers = 0;
        var heldPolicies = 0;
        var heldProducers = 0;
        string? heldEpoch = null;
        CancellationToken heldToken = default;
        builder.Permissions.RequireRequestPolicy(async (request, cancellation) =>
        {
            Require(request.Context.WindowId == "policy" && request.Context.WebViewId == "policy:main"
                && request.Context.Origin.Scheme == "netwiv" && request.Context.Origin.Host == "app"
                && Guid.TryParseExact(request.Context.DocumentEpoch, "N", out _));
            cancellation.ThrowIfCancellationRequested();
            switch (request.Endpoint)
            {
                case "policy-unary":
                    Interlocked.Increment(ref unaryPolicies);
                    await Task.Yield(); // The approved handler must still enter on AppKit's thread.
                    return request.Arguments.ValueKind == JsonValueKind.String && request.Arguments.GetString() == "tainted"
                        ? JsonSerializer.SerializeToElement("sanitized", SmokeJson.Default.String) : null;
                case "policy-bytes":
                case "policy-upload":
                    Interlocked.Increment(ref deniedPolicies);
                    return null;
                case "policy-ungranted":
                case "policy-explicit-deny":
                    Interlocked.Increment(ref grantBypassPolicies);
                    return request.Arguments;
                case "policy-held":
                    Interlocked.Increment(ref heldPolicies);
                    heldEpoch = request.Context.DocumentEpoch;
                    heldToken = cancellation;
                    using (cancellation.Register(() => heldCancelled.TrySetResult()))
                    {
                        heldEntered.TrySetResult();
                        try
                        {
                            // Deliberately approve after cancellation. The core must
                            // reject this stale approval before opening a producer.
                            await releasePolicy.Task.ConfigureAwait(false);
                            return JsonSerializer.SerializeToElement("sanitized", SmokeJson.Default.String);
                        }
                        finally { heldFinished.TrySetResult(); }
                    }
                default: return request.Arguments;
            }
        });
        builder.Endpoints.Add("policy-unary", SmokeJson.Default.String, SmokeJson.Default.String, (value, _, _) =>
        {
            Require(value == "sanitized" && AppleNative.IsMainThread() != 0);
            Interlocked.Increment(ref rewrittenHandlers);
            return ValueTask.FromResult(value);
        });
        foreach (var name in new[] { "policy-ungranted", "policy-explicit-deny" })
            builder.Endpoints.Add(name, SmokeJson.Default.String, SmokeJson.Default.String, (value, _, _) =>
            { Interlocked.Increment(ref blockedProducers); return ValueTask.FromResult(value); });
        builder.Endpoints.AddBinary("policy-bytes", SmokeJson.Default.String, (_, _, _) =>
        { Interlocked.Increment(ref blockedProducers); return ValueTask.FromResult<Stream>(new MemoryStream([1])); });
        builder.Endpoints.AddUpload("policy-upload", SmokeJson.Default.String, SmokeJson.Default.String, (value, _, _, _) =>
        { Interlocked.Increment(ref blockedProducers); return ValueTask.FromResult(value); });
        builder.Endpoints.Add("policy-held", SmokeJson.Default.String, SmokeJson.Default.String, (_, _, _) =>
        { Interlocked.Increment(ref heldProducers); return ValueTask.FromResult("stale-policy-secret"); });
        builder.Endpoints.Add("policy-report", SmokeJson.Default.String, SmokeJson.Default.Boolean, (value, _, _) =>
        { Require(reports.Writer.TryWrite(value)); return ValueTask.FromResult(true); });
        builder.Endpoints.Add("policy-probe", SmokeJson.Default.Boolean, SmokeJson.Default.Boolean, (_, _, _) =>
        {
            Require(heldFinished.Task.IsCompletedSuccessfully && heldToken.IsCancellationRequested
                && Volatile.Read(ref heldProducers) == 0 && Volatile.Read(ref blockedProducers) == 0);
            return ValueTask.FromResult(true);
        });
        foreach (var name in new[] { "policy-unary", "policy-bytes", "policy-upload", "policy-held", "policy-report", "policy-probe", "policy-explicit-deny" })
            builder.Permissions.AllowLocal(name);
        builder.Permissions.DenyLocal("policy-explicit-deny");
        MacOSWindowHost? native = null;
        DesktopSession? running = null;
        Task? startup = null;
        using var app = builder.Build();
        app.Run(session => { running = session; startup = Check(session); return new ValueTask(startup); });
        (startup ?? throw new InvalidOperationException("The policy fixture did not start.")).GetAwaiter().GetResult();
        Require(unaryPolicies == 2 && rewrittenHandlers == 1 && deniedPolicies == 2 && grantBypassPolicies == 0
            && blockedProducers == 0 && heldPolicies == 1 && heldProducers == 0 && running?.State == DesktopSessionState.Stopped
            && native is { Handle: 0, HasCallbackRoot: false, PendingResourceCount: 0 });
        Console.WriteLine("PASS: actual WK trusted policy rewrite/deny, native sender identity, unchanged grants, pre-producer binary/upload denial and navigation-revoked late approval/reply");
        return 0;

        async Task Check(DesktopSession session)
        {
            var window = await session.CreateWindowAsync(new WindowOptions { Id = "policy", Visible = false, InitiallyFocused = false },
                new WebViewOptions { Context = new BrowserContextOptions { Ephemeral = true }, ResourceHandler = Resource });
            native = (MacOSWindowHost)window.Host;
            try
            {
                await Report("initial:passed");
                await heldEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await window.NavigateAsync(new Uri("netwiv://app/after.html"));
                await Report("replacement:ready");
                await heldCancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Require(heldEpoch is not null && !window.IsDocumentCurrent(heldEpoch));
                releasePolicy.TrySetResult();
                await heldFinished.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await window.WebView.EvaluateAsync("void this.policyFixture.checkReplacement();");
                await Report("replacement:clean");
            }
            finally
            {
                releasePolicy.TrySetResult();
                await window.CloseAsync();
                await session.StopAsync();
            }
        }
        async Task Report(string expected)
        {
            var actual = await reports.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            if (actual != expected) throw new InvalidOperationException("The policy guest assertion failed: " + actual);
        }
    }

    private static ValueTask<ResourceResponse> Resource(ResourceRequest request, CancellationToken _)
    {
        var path = request.Uri.AbsolutePath;
        if (path == "/netwiv-desktop.js") return ValueTask.FromResult(new ResourceResponse(200, "text/javascript", MacIpcAssets.Sdk));
        if (MacIpcAssets.Modules.TryGetValue(path, out var module)) return ValueTask.FromResult(new ResourceResponse(200, "text/javascript", module));
        var page = path == "/index.html" ? InitialPage : path == "/after.html" ? ReplacementPage : null;
        return ValueTask.FromResult(page is null ? new ResourceResponse(404, "text/plain", ReadOnlyMemory<byte>.Empty)
            : new ResourceResponse(200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(page)));
    }
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static void Require(bool condition) { if (!condition) throw new InvalidOperationException("Trusted WK request policy assertion failed."); }

    private const string InitialPage = """
        <!doctype html><meta charset=utf-8><title>Owned policy fixture</title><script type=module>
        import {connectDesktopClient,defineEndpoint,defineBinaryEndpoint,defineUploadEndpoint} from '/netwiv-desktop.js';
        const client=await connectDesktopClient(),invoke=(name,value)=>client.invoke(defineEndpoint(name),value);
        const report=value=>invoke('policy-report',value);
        const denied=async action=>{try{await action();throw Error('policy denial absent');}catch(error){if(error.code!=='permission_denied')throw error;}};
        try{
          if(await invoke('policy-unary','tainted')!=='sanitized')throw Error('policy rewrite');
          await denied(()=>invoke('policy-unary','rejected'));
          await denied(()=>invoke('policy-ungranted','tainted'));
          await denied(()=>invoke('policy-explicit-deny','tainted'));
          const bytes=client.binary(defineBinaryEndpoint('policy-bytes'),'tainted',{bufferSize:1});
          await denied(()=>bytes.next());
          let pulls=0;const source=(function*(){pulls++;yield new Uint8Array([1,2,3]);})();
          await denied(()=>client.upload(defineUploadEndpoint('policy-upload'),'tainted',source));
          if(pulls!==0)throw Error('upload body credit preceded policy approval');
          await report('initial:passed');
          void invoke('policy-held','tainted').catch(()=>{});
        }catch(error){await report('FAIL:'+String(error));}
        </script>
        """;
    private const string ReplacementPage = """
        <!doctype html><meta charset=utf-8><title>Owned replacement policy document</title><script type=module>
        import {connectDesktopClient,defineEndpoint} from '/netwiv-desktop.js';
        const actual=window,client=await connectDesktopClient(),report=value=>client.invoke(defineEndpoint('policy-report'),value);
        let stale=false;actual.__NETWIV_DESKTOP__.subscribe(message=>{if(message.value==='stale-policy-secret')stale=true;});
        actual.policyFixture={async checkReplacement(){try{
          if(!await client.invoke(defineEndpoint('policy-probe'),true))throw Error('policy producer probe');
          await new Promise(resolve=>setTimeout(resolve,80));
          if(stale)throw Error('stale policy reply entered replacement document');await report('replacement:clean');
        }catch(error){await report('FAIL:'+String(error));}}};
        await report('replacement:ready');
        </script>
        """;
}
