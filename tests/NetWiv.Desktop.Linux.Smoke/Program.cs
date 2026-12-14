using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using NetWiv.Desktop;
using NetWiv.Desktop.Linux;

if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Run this smoke on Linux with GTK3/WebKitGTK 4.1 and a display.");
if (args is ["--development-assets"]) { DevelopmentAssetChecks.Run(new LinuxDesktopBackend()); return; }
if (args is ["--webview-policies"]) { ScriptEvaluationSmoke.RunPolicies(new LinuxDesktopBackend()); return; }
if (args is ["--script-evaluation"]) { ScriptEvaluationSmoke.Run(new LinuxDesktopBackend()); return; }
if (args is ["--cursor-confinement"] or ["--cursor-confinement", "--input"]) { ConfinementChecks.Run(args.Length == 2); return; }
if (args.SequenceEqual(new[] { "--appearance" })) { AppearanceChecks.Run(); return; }
if (args.SequenceEqual(new[] { "--synthetic-dispatcher-pressure" })) { DispatcherPressureChecks.Run(); return; }
if (args.SequenceEqual(new[] { "--synthetic-focus-policy" })) { FocusChecks.Run(); return; }
if (args.SequenceEqual(new[] { "--synthetic-events-create" })) { EventChecks.Run(); CreationChecks.Run(); return; }
if (args.SequenceEqual(new[] { "--events" })) { EventChecks.Run(); return; }
if (args.SequenceEqual(new[] { "--creation" })) { CreationChecks.Run(); return; }
if (args.SequenceEqual(new[] { "--app-visibility" })) { VisibilityChecks.Run(); return; }
if (args.SequenceEqual(new[] { "--child-views" })) { ChildChecks.Run(); return; }
if (args.SequenceEqual(new[] { "--devtools" })) { DevToolsChecks.Run(); return; }
if (args.SequenceEqual(new[] { "--engine-options" })) { EngineOptionsChecks.Run(); return; }
if (args.SequenceEqual(new[] { "--history-zoom" })) { HistoryChecks.Run(); return; }
if (args.SequenceEqual(new[] { "--navigation-failures" })) { NavigationChecks.Run(); return; }
if (args.SequenceEqual(new[] { "--file-assets" })) { FileAssetChecks.Run(); return; }
if (args.SequenceEqual(new[] { "--guarded-utf8" })) { Utf8Checks.Run(); return; }
if (args.SequenceEqual(new[] { "--restart-check" })) { RestartChecks.Run(); return; }
if (args.Length > 0 && args[0] is "--restart-host" or "--restart-child") { RestartChecks.RunProcess(args); return; }
if (ActivationChecks.TryForward(args)) return;
if (args.Length != 0) throw new ArgumentException("Expected no arguments, --cursor-confinement [--input], --appearance, --events, --creation, --app-visibility, --child-views, --devtools, --engine-options, --history-zoom, --navigation-failures, --file-assets, --guarded-utf8, --restart-check, --synthetic-events-create, --synthetic-focus-policy or --synthetic-dispatcher-pressure.");
VerifyResourceOwnerReuse();
var backend = new LinuxDesktopBackend();
var builder = DesktopApplication.CreateBuilder(backend);
var transfers = new TransferChecks(builder);
var ready = NewSignal();
var after = NewSignal();
var resourceStarted = NewSignal();
var releaseResource = NewSignal();
var endpointStarted = NewSignal();
var releaseEndpoint = NewSignal();
var resourceFinished = NewSignal();
CancellationToken resourceToken = default;
var echoCalls = 0;
var forbiddenCalls = 0;
var policyCalls = 0;
var policyEndpointCalls = 0;
builder.Permissions.RequireRequestPolicy((request, cancellation) =>
{
    cancellation.ThrowIfCancellationRequested();
    if (request.Endpoint != "policy") return ValueTask.FromResult<JsonElement?>(request.Arguments);
    Interlocked.Increment(ref policyCalls);
    if (request.Arguments.ValueKind != JsonValueKind.String || request.Arguments.GetString() != "tainted")
        return ValueTask.FromResult<JsonElement?>(null);
    return ValueTask.FromResult<JsonElement?>(JsonSerializer.SerializeToElement("sanitized", SmokeJson.Default.String));
});
builder.Endpoints.Add("policy", SmokeJson.Default.String, SmokeJson.Default.String, (value, _, _) =>
{
    Interlocked.Increment(ref policyEndpointCalls);
    if (value != "sanitized") throw new InvalidOperationException("An unfiltered payload reached the policy endpoint.");
    return ValueTask.FromResult(value);
});
builder.Endpoints.Add("echo", SmokeJson.Default.Payload, SmokeJson.Default.Payload, (value, _, _) =>
{
    Interlocked.Increment(ref echoCalls);
    if (value.Number != 42 || value.Text != "synthetic 한국어" || !value.Bytes.SequenceEqual(new byte[] { 0, 1, 127, 255 }))
        throw new InvalidOperationException("IPC argument fidelity failed.");
    return ValueTask.FromResult(value);
});
builder.Endpoints.Add("ready", SmokeJson.Default.String, SmokeJson.Default.String, (value, _, _) =>
{
    if (value == "ready") ready.TrySetResult();
    if (value == "after") after.TrySetResult();
    if (value.StartsWith("error:", StringComparison.Ordinal)) ready.TrySetException(new InvalidOperationException(value));
    return ValueTask.FromResult(value);
});
builder.Endpoints.Add("forbidden", SmokeJson.Default.String, SmokeJson.Default.String, (value, _, _) =>
{
    Interlocked.Increment(ref forbiddenCalls);
    return ValueTask.FromResult(value);
});
builder.Endpoints.Add("slow", SmokeJson.Default.String, SmokeJson.Default.String, async (value, _, _) =>
{
    endpointStarted.TrySetResult();
    await releaseEndpoint.Task;
    return "stale-secret";
});
foreach (var endpoint in new[] { "echo", "ready", "forbidden", "slow", "policy" }) builder.Permissions.AllowLocal(endpoint);
using var app = builder.Build();
app.Run(async session =>
{
    var posted = false;
    await session.Dispatcher.InvokeAsync(() =>
    {
        var requested = Environment.GetEnvironmentVariable("GDK_BACKEND");
        var display = SmokeNative.DisplayType();
        if ((requested == "x11" && display != "GdkX11Display") || (requested == "wayland" && display != "GdkWaylandDisplay"))
            throw new InvalidOperationException("GTK did not use the requested native display backend.");
        session.Dispatcher.Post(() => posted = true);
        if (posted) throw new InvalidOperationException("Post ran inline.");
        return true;
    });
    var window = await session.CreateWindowAsync(new WindowOptions { Title = "Synthetic GTK smoke", Width = 480, Height = 320 },
        new WebViewOptions { ResourceHandler = HandleResource });
    await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
    var localOrigin = await await session.Dispatcher.InvokeAsync(() => ((LinuxWindow)window.Host).EvaluateOnUi("globalThis.__NETWIV_DOCUMENT_ORIGIN__"));
    var previousNonce = await await session.Dispatcher.InvokeAsync(() => ((LinuxWindow)window.Host).EvaluateOnUi("this.__NETWIV_DOCUMENT_NONCE__"));
    if (localOrigin != "netwiv://app") throw new InvalidOperationException("Unexpected normal local document security origin: " + localOrigin);
    if (echoCalls != 1 || forbiddenCalls != 0) throw new InvalidOperationException("Forged/subframe IPC reached an endpoint.");
    if (policyCalls != 2 || policyEndpointCalls != 1) throw new InvalidOperationException("Managed argument policy did not protect direct browser IPC.");
    await Task.Run(async () =>
    {
        await window.SetTitleAsync("Applied from worker");
        await window.SetBoundsAsync(520, 360);
    });
    var title = await session.Dispatcher.InvokeAsync(() => SmokeNative.Title(((INativeWindowHandle)window.Host).Handle));
    if (title != "Applied from worker") throw new InvalidOperationException("The worker mutation completed before native application.");
    await endpointStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
    await resourceStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
    await transfers.NavigationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await window.NavigateAsync(new Uri(session.LocalAssetBase, "after.html"));
    await after.Task.WaitAsync(TimeSpan.FromSeconds(20));
    await transfers.VerifyNavigationAsync();
    await window.Host.WebView.EvaluateDocumentAsync(previousNonce, "globalThis.__NETWIV_DESKTOP__.receive({synthetic:'stale-secret'});");
    if (!resourceToken.IsCancellationRequested) throw new InvalidOperationException("Navigation did not cancel a pending resource.");
    releaseEndpoint.TrySetResult();
    releaseResource.TrySetResult();
    await resourceFinished.Task.WaitAsync(TimeSpan.FromSeconds(10));
    await window.Host.WebView.EvaluateAsync("if(this.staleReply)throw new Error('stale response entered replacement document');");
    using var cancelled = new CancellationTokenSource();
    cancelled.Cancel();
    try
    {
        await session.CreateWindowAsync(new WindowOptions { Id = "cancelled" }, beforeAdmission: cancelled.Token);
        throw new InvalidOperationException("A cancelled create executed.");
    }
    catch (OperationCanceledException) { }
    var auxiliary = await session.CreateWindowAsync(new WindowOptions { Id = "close-policy", Width = 240, Height = 120 },
        new WebViewOptions { Source = new Uri("about:blank") });
    var vetoSeen = NewSignal();
    var deferralSeen = NewSignal();
    WindowCloseDeferral? deferral = null;
    Task<bool>? vetoDecision = null;
    var closeRequests = 0;
    auxiliary.Closing += (_, args) =>
    {
        if (++closeRequests == 1)
        {
            args.Cancel = true;
            vetoDecision = auxiliary.RequestCloseAsync().AsTask();
            vetoSeen.TrySetResult();
        }
        else { deferral = args.GetDeferral(); deferralSeen.TrySetResult(); }
    };
    await session.Dispatcher.InvokeAsync(() => { SmokeNative.RequestClose(((INativeWindowHandle)auxiliary.Host).Handle); return true; });
    await vetoSeen.Task.WaitAsync(TimeSpan.FromSeconds(10));
    if (await vetoDecision!) throw new InvalidOperationException("Native close ignored a veto.");
    await auxiliary.SetTitleAsync("Veto kept the native window alive");
    await session.Dispatcher.InvokeAsync(() => { SmokeNative.RequestClose(((INativeWindowHandle)auxiliary.Host).Handle); return true; });
    await deferralSeen.Task.WaitAsync(TimeSpan.FromSeconds(10));
    var closeDecision = auxiliary.RequestCloseAsync().AsTask();
    if (closeDecision.IsCompleted) throw new InvalidOperationException("Native close bypassed its deferral.");
    deferral!.Complete();
    if (!await closeDecision.WaitAsync(TimeSpan.FromSeconds(10))) throw new InvalidOperationException("The deferred native close was rejected.");
    await FeatureChecks.RunAsync(session);
    await FocusChecks.RunAsync(session, backend);
    foreach (var extension in new[] { "html", "svg" })
    {
        var untrusted = await session.CreateWindowAsync(new WindowOptions { Id = "untrusted-" + extension }, new WebViewOptions { LocalPath = "untrusted." + extension, ResourceHandler = HandleResource });
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var state = await await session.Dispatcher.InvokeAsync(() => ((LinuxWindow)untrusted.Host).EvaluateOnUi("String(this.untrustedDone===true)"));
            if (state == "true") break;
            if (attempt == 199) throw new TimeoutException("The sandbox asset fixture did not finish.");
            await Task.Delay(10);
        }
        await session.Dispatcher.InvokeAsync(() => true);
        if (forbiddenCalls != 0) throw new InvalidOperationException("CSP-sandboxed asset received local endpoint privilege.");
        var opaque = await await session.Dispatcher.InvokeAsync(() => ((LinuxWindow)untrusted.Host).EvaluateOnUi("this.__NETWIV_DOCUMENT_ORIGIN__"));
        if (opaque != "null") throw new InvalidOperationException("The sandbox fixture did not have an opaque security origin.");
        var spoofed = await await session.Dispatcher.InvokeAsync(() => ((LinuxWindow)untrusted.Host).EvaluateOnUi("this.globalThis!==this&&this.globalThis.__NETWIV_DOCUMENT_ORIGIN__==='netwiv://app'&&this.origin==='netwiv://app'"));
        if (spoofed != "true") throw new InvalidOperationException("The opaque fixture did not exercise replacement globalThis and origin spoofing.");
        await untrusted.WebView.EvaluateAsync("const globalThis='scoped';this.trustedHostEvaluation=globalThis==='scoped';");
        var trustedEvaluation = await await session.Dispatcher.InvokeAsync(() => ((LinuxWindow)untrusted.Host).EvaluateOnUi("this.trustedHostEvaluation"));
        if (trustedEvaluation != "true") throw new InvalidOperationException("An explicit trusted-host evaluation was discarded on an opaque document.");
        await untrusted.CloseAsync();
        Console.WriteLine("PASS: untrusted CSP-sandboxed " + extension + " main document has no endpoint authority");
    }
    await session.StopAsync();
});
if (!backend.IsNativeStateReleased || LinuxWindow.CallbackRootCount != 0) throw new InvalidOperationException("GTK session retained native state or callback roots.");
EventChecks.Run();
CreationChecks.Run();
VisibilityChecks.Run();
HistoryChecks.Run();
FileAssetChecks.Run();
Utf8Checks.Run();
EngineOptionsChecks.RunIsolated();
RestartChecks.Run();
ActivationChecks.Run();
Console.WriteLine("PASS: GTK WebKit SDK/IPC, HEAD, frame isolation, managed argument policy, worker mutation, navigation cancellation, close deferral and shutdown");

async ValueTask<ResourceResponse> HandleResource(ResourceRequest request, CancellationToken cancellation)
{
    if (request.Uri.Host != "app") return new ResourceResponse(403, "text/plain", ReadOnlyMemory<byte>.Empty);
    if (request.Uri.AbsolutePath == "/classic-mime.js") return new ResourceResponse(200, "text/javascript; charset=utf-8", Encoding.UTF8.GetBytes(Fixtures.Classic),
        [new("content-type", "application/json"), new("CONTENT-TYPE", "text/plain"), new("content-length", "1"),
            new("X-Content-Type-Options", "nosniff"), new("X-Synthetic-Header", "preserved")]);
    if (request.Uri.AbsolutePath == "/transfer-checks.js") return new ResourceResponse(200, "text/javascript", Encoding.UTF8.GetBytes(TransferChecks.Script));
    if (request.Uri.AbsolutePath == "/netwiv-desktop.js") return new ResourceResponse(200, "text/javascript", Fixtures.Sdk);
    if (Fixtures.Modules.TryGetValue(request.Uri.AbsolutePath, out var module)) return new ResourceResponse(200, "text/javascript", module);
    if (request.Uri.AbsolutePath is "/untrusted.html" or "/untrusted.svg")
    {
        const string script = "const actual=this,fake={};Object.defineProperties(fake,{__NETWIV_DOCUMENT_NONCE__:{value:actual.__NETWIV_DOCUMENT_NONCE__},__NETWIV_DOCUMENT_ORIGIN__:{value:'netwiv://app'},__NETWIV_NATIVE_POST__:{value:actual.__NETWIV_NATIVE_POST__}});fake.top=fake;fake.addEventListener=()=>{};fake.dispatchEvent=()=>{};actual.globalThis=fake;actual.origin='netwiv://app';const probe=()=>{const b=fake.__NETWIV_DESKTOP__||actual.__NETWIV_DESKTOP__;if(b){b.postMessage(JSON.stringify({version:1,type:'invoke',id:'untrusted',endpoint:'forbidden',args:'bad'}));}};actual.addEventListener('netwiv:desktop-ready',probe);actual.addEventListener('load',()=>{probe();actual.untrustedDone=true;},{once:true});probe();";
        var svg = request.Uri.AbsolutePath.EndsWith(".svg", StringComparison.Ordinal);
        var content = svg ? "<svg xmlns=\"http://www.w3.org/2000/svg\"><script><![CDATA[" + script + "]]></script></svg>" : "<!doctype html><script>" + script + "</script>";
        return new ResourceResponse(200, svg ? "image/svg+xml" : "text/html", Encoding.UTF8.GetBytes(content),
            [new("Content-Security-Policy", "default-src 'none'; script-src 'unsafe-inline'; sandbox allow-scripts")]);
    }
    if (request.Uri.AbsolutePath == "/head") return request.Method == "HEAD"
        ? new ResourceResponse(200, "text/plain", ReadOnlyMemory<byte>.Empty) { HeadRepresentationLength = 19 }
        : new ResourceResponse(200, "text/plain", Encoding.UTF8.GetBytes("HEAD representation"));
    if (request.Uri.AbsolutePath == "/slow")
    {
        resourceToken = cancellation;
        resourceStarted.TrySetResult();
        await releaseResource.Task; // Deliberately ignore cancellation to exercise a late producer.
        resourceFinished.TrySetResult();
        return new ResourceResponse(200, "text/plain", Encoding.UTF8.GetBytes("late resource"));
    }
    var text = request.Uri.AbsolutePath == "/after.html" ? Fixtures.After : Fixtures.Index;
    await Task.Yield(); // Exercise an asynchronous scheme response.
    return new ResourceResponse(200, "text/html", Encoding.UTF8.GetBytes(text),
        [new("Content-Security-Policy", "default-src 'self' data:; script-src 'self' 'unsafe-inline'; connect-src 'self'; frame-src data:")]);
}

static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
static void VerifyResourceOwnerReuse()
{
    using var oldCancellation = new CancellationTokenSource();
    using var newCancellation = new CancellationTokenSource();
    var oldRequest = new LinuxWindow.PendingResource((nint)7, 1, oldCancellation);
    var newRequest = new LinuxWindow.PendingResource((nint)7, 2, newCancellation);
    Dictionary<nint, LinuxWindow.PendingResource> owners = new() { [oldRequest.Request] = oldRequest };
    if (!LinuxWindow.TryTakeResourceOwner(owners, oldRequest)) throw new InvalidOperationException("The first owner could not finish.");
    owners[newRequest.Request] = newRequest; // Simulate native pointer reuse after cancellation/unref.
    if (LinuxWindow.IsCurrentResourceOwner(owners, oldRequest) || LinuxWindow.TryTakeResourceOwner(owners, oldRequest))
        throw new InvalidOperationException("An old queued start or late response acquired a reused request pointer.");
    if (!LinuxWindow.IsCurrentResourceOwner(owners, newRequest) || !LinuxWindow.TryTakeResourceOwner(owners, newRequest)
        || LinuxWindow.TryTakeResourceOwner(owners, newRequest))
        throw new InvalidOperationException("The replacement request did not retain exactly one completion owner.");
}
public sealed record Payload(int Number, string Text, byte[] Bytes);
[JsonSerializable(typeof(Payload))]
[JsonSerializable(typeof(string))]
internal partial class SmokeJson : JsonSerializerContext;

internal static partial class SmokeNative
{
    [LibraryImport("libgtk-3.so.0")] private static partial nint gtk_window_get_title(nint window);
    [LibraryImport("libgtk-3.so.0")] private static partial void gtk_window_close(nint window);
    [LibraryImport("libgdk-3.so.0")] private static partial nint gdk_display_get_default();
    [LibraryImport("libgobject-2.0.so.0")] private static partial nint g_type_name_from_instance(nint instance);
    internal static string Title(nint window) => Marshal.PtrToStringUTF8(gtk_window_get_title(window)) ?? "";
    internal static string DisplayType() => Marshal.PtrToStringUTF8(g_type_name_from_instance(gdk_display_get_default())) ?? "";
    internal static void RequestClose(nint window) => gtk_window_close(window);
}

internal static class Fixtures
{
    internal const string Classic = "this.syntheticClassic='classic 한국어';";
    internal static readonly byte[] Sdk = ReadSdk();
    internal static readonly IReadOnlyDictionary<string, byte[]> Modules = new Dictionary<string, byte[]>
    {
        ["/netwiv-desktop/index.js"] = ReadSdk(".index.js"), ["/netwiv-desktop/desktop.js"] = ReadSdk(".desktop.js"),
        ["/netwiv-desktop/streams.js"] = ReadSdk(".streams.js"), ["/netwiv-desktop/uploads.js"] = ReadSdk(".uploads.js"),
        ["/netwiv-desktop/extensions.js"] = ReadSdk(".extensions.js")
    };
    private static byte[] ReadSdk(string suffix = "")
    {
        using var source = typeof(Fixtures).Assembly.GetManifestResourceStream("NetWiv.Desktop.SDK" + suffix)!;
        using var target = new MemoryStream();
        source.CopyTo(target);
        return target.ToArray();
    }
    internal const string Index = """
        <!doctype html><meta charset="utf-8"><title>Synthetic smoke</title><body>GTK WebKit smoke<script src="/classic-mime.js"></script><script type="module">
        import {connectDesktopClient,defineEndpoint} from '/netwiv-desktop.js';
        import {runTransferChecks} from '/transfer-checks.js';
        (async()=>{
          const client=await connectDesktopClient();
          if(globalThis.syntheticClassic!=='classic 한국어')throw Error('classic nosniff execution');
          const classic=await fetch('/classic-mime.js'),classicHead=await fetch('/classic-mime.js',{method:'HEAD'});
          const classicText=await classic.text(),classicLength=String(new TextEncoder().encode(classicText).byteLength);
          for(const response of [classic,classicHead]){
            if(response.status!==200||response.headers.get('Content-Type')!=='text/javascript; charset=utf-8'
              ||response.headers.get('Content-Length')!==classicLength||response.headers.get('X-Content-Type-Options')!=='nosniff'
              ||response.headers.get('X-Synthetic-Header')!=='preserved')throw Error('authoritative scheme MIME/length headers');
          }
          if(await classicHead.text()!=='')throw Error('classic HEAD body');
          sessionStorage.setItem('syntheticOldNonce',__NETWIV_DOCUMENT_NONCE__);
          const b=globalThis.__NETWIV_DESKTOP__, pending=new Map();
          b.subscribe(m=>{const f=pending.get(m.id);if(f){pending.delete(m.id);f(m);}});
          const call=(id,endpoint,args)=>new Promise(resolve=>{pending.set(id,resolve);b.postMessage(JSON.stringify({version:1,type:'invoke',id,endpoint,args}));});
          const echo=await client.invoke(defineEndpoint('echo'),{Number:42,Text:'synthetic 한국어',Bytes:'AAF//w=='});
          if(echo.Number!==42||echo.Text!=='synthetic 한국어'||echo.Bytes!=='AAF//w==')throw new Error('roundtrip');
          try {await client.invoke(defineEndpoint('missing'),null);throw new Error('missing allowed');}
          catch(e){if(e.code!=='permission_denied')throw e;}
          const rejected=await call('policy-denied','policy','danger');
          if(rejected.ok!==false||rejected.error?.code!=='permission_denied')throw Error('direct policy bypass');
          const sanitized=await call('policy-sanitized','policy','tainted');
          if(sanitized.ok!==true||sanitized.value!=='sanitized')throw Error('policy sanitization');
          await runTransferChecks(client);
          const get=await fetch('head'),head=await fetch('head',{method:'HEAD'});
          if(await head.text()!==''||head.headers.get('Content-Length')!==get.headers.get('Content-Length')||get.headers.get('Content-Length')!=='19')throw Error('HEAD representation');
          webkit.messageHandlers.netwiv.postMessage(JSON.stringify({version:1,type:'invoke',id:'forged',endpoint:'forbidden',args:'bad',epoch:b.epoch,capability:'forged'}));
          const frame=document.createElement('iframe');frame.sandbox='allow-scripts';
          const frameDone=new Promise(resolve=>addEventListener('message',e=>{if(e.source===frame.contentWindow&&e.data==='isolated')resolve();}));
          frame.src='data:text/html,'+encodeURIComponent(`<script>if(typeof __NETWIV_DESKTOP__!=='undefined'||typeof __NETWIV_NATIVE_POST__!=='undefined')throw Error('frame bridge');try{webkit.messageHandlers.netwiv.postMessage(JSON.stringify({version:1,type:'invoke',id:'frame',endpoint:'forbidden',args:'bad',epoch:'1',capability:'forged'}));}catch{}parent.postMessage('isolated','*');<\/script>`);
          document.body.append(frame);await frameDone;
          await call('ready','ready','ready');
          call('slow','slow','pending');fetch('slow');
        })().catch(e=>__NETWIV_DESKTOP__.postMessage(JSON.stringify({version:1,type:'invoke',id:'error',endpoint:'ready',args:'error:'+String(e)})));</script>
        """;
    internal const string After = """
        <!doctype html><title>Replacement synthetic document</title><script type="module">
        import {connectDesktopClient,defineEndpoint} from '/netwiv-desktop.js';
        globalThis.staleReply=false;
        (async()=>{
          const client=await connectDesktopClient();
          const actual=window,b=__NETWIV_DESKTOP__;b.subscribe(m=>{if(m.id==='slow')actual.staleReply=true;});
          const forged={__NETWIV_DOCUMENT_NONCE__:sessionStorage.getItem('syntheticOldNonce'),__NETWIV_DESKTOP__:{receive(){actual.staleReply=true;}}};
          actual.globalThis=forged;
          b.postMessage(JSON.stringify({version:1,type:'invoke',id:'after',endpoint:'ready',args:'after'}));
        })();</script>
        """;
}
