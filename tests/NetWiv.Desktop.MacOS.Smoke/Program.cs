using System.Text;
using System.Text.Json.Serialization;
using NetWiv.Desktop;
using NetWiv.Desktop.MacOS;

if (!OperatingSystem.IsMacOS() || System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture != System.Runtime.InteropServices.Architecture.Arm64)
{
    Console.Error.WriteLine("UNAVAILABLE: this smoke requires an interactive macOS arm64 session.");
    return 2;
}
if (args is ["--development-assets"]) return DevelopmentAssetChecks.Run(new MacOSDesktopBackend());
if (args is ["--script-evaluation"]) return ScriptEvaluationSmoke.Run(new MacOSDesktopBackend());
if (args is ["--webview-policies"]) return ScriptEvaluationSmoke.RunPolicies(new MacOSDesktopBackend());
if (args is ["--proxy-routing"]) return MacProxyChecks.Run();
if (args.Contains("--activation-startup", StringComparer.Ordinal)) return MacActivationSmoke.Run();
if (args.Contains("--focus-policy", StringComparer.Ordinal)) return MacFocusSmoke.Run(args.Contains("--active-focus", StringComparer.Ordinal));
if (args.Contains("--focus-entry", StringComparer.Ordinal)) return MacFocusEntryChecks.Run(args.Contains("--wait-for-activation", StringComparer.Ordinal));
if (args.Contains("--ipc-checks", StringComparer.Ordinal)) return MacIpcChecks.Run();
if (args.Contains("--binary-replies", StringComparer.Ordinal)) return MacBinaryReplySmoke.Run();
if (args.Contains("--history-zoom", StringComparer.Ordinal)) return MacHistoryChecks.Run();
if (args.Contains("--navigation-failures", StringComparer.Ordinal)) return MacNavigationChecks.Run();
if (args.Contains("--file-assets", StringComparer.Ordinal)) return MacFileAssetChecks.Run();
if (args.Length != 0 && args[0] is "--restart" or "--restart-host" or "--restart-child") return MacRestartSmoke.Run(args);
if (args.Contains("--close-policy", StringComparer.Ordinal)) return MacCloseSmoke.Run();
if (args.Contains("--request-policy", StringComparer.Ordinal)) return MacPolicySmoke.Run();
var expectedBundle = Option("--expected-bundle-id");
var completionFile = Option("--completion");
if (completionFile is not null && expectedBundle is null) throw new ArgumentException("A bundle completion assertion requires an expected identity.");
if (expectedBundle is not null)
{
    var nativeIdentifier = AppleNative.BundleIdentifier();
    try
    {
        if (System.Runtime.InteropServices.Marshal.PtrToStringUTF8(nativeIdentifier) != expectedBundle)
            throw new InvalidOperationException("The native application bundle identity does not match its configured identity.");
    }
    finally { AppleNative.StringFree(nativeIdentifier); }
}

var backend = new MacOSDesktopBackend();
var builder = DesktopApplication.CreateBuilder(backend);
builder.ExitOnLastWindowClose = false;
var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var opaqueDocument = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var childReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var rendererBusy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var resourceStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var resourceStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var releaseResponse = new TaskCompletionSource<ResourceResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
var echoCalls = 0;
var deniedCalls = 0;
var reportCalls = 0;
var completed = false;
var previousNonce = "";
builder.Endpoints.Add("echo", SmokeJson.Default.SmokePayload, SmokeJson.Default.SmokePayload,
    (payload, _, _) => { Interlocked.Increment(ref echoCalls); return ValueTask.FromResult(payload); });
builder.Endpoints.Add("forbidden", SmokeJson.Default.Boolean, SmokeJson.Default.Boolean,
    (value, _, _) => { Interlocked.Increment(ref deniedCalls); return ValueTask.FromResult(value); });
builder.Endpoints.Add("report", SmokeJson.Default.String, SmokeJson.Default.Boolean, (stage, _, _) =>
{
    Interlocked.Increment(ref reportCalls);
    if (stage.StartsWith("first:", StringComparison.Ordinal))
    {
        previousNonce = stage[6..];
        if (!Guid.TryParseExact(previousNonce, "N", out _)) throw new InvalidOperationException("Missing synthetic document nonce.");
        first.TrySetResult();
    }
    else if (stage == "second") second.TrySetResult();
    else if (stage == "child-ready") childReady.TrySetResult();
    else if (stage == "renderer-busy") rendererBusy.TrySetResult();
    else throw new InvalidOperationException("Unexpected smoke stage.");
    return ValueTask.FromResult(true);
});
builder.Permissions.AllowLocal("echo");
builder.Permissions.AllowLocal("report");
builder.Permissions.AllowLocal("forbidden");
builder.Permissions.DenyLocal("forbidden");
using var app = builder.Build();
app.Run(async session =>
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    var window = await session.CreateWindowAsync(new WindowOptions { Title = "NetWiv synthetic WK smoke", Width = 640, Height = 480 },
        new WebViewOptions { ResourceHandler = Resource }, timeout.Token);
    var nativeHost = (MacOSWindowHost)window.Host;
    try
    {
        await first.Task.WaitAsync(timeout.Token);
        await resourceStarted.Task.WaitAsync(timeout.Token);
        await Task.Run(async () =>
        {
            await window.SetTitleAsync("NetWiv synthetic worker mutation");
            await window.SetBoundsAsync(680, 500);
        }, timeout.Token);
        await window.NavigateAsync(new Uri("netwiv://app/second.html"));
        await second.Task.WaitAsync(timeout.Token);
        await resourceStopped.Task.WaitAsync(timeout.Token);
        await window.NavigateAsync(new Uri("netwiv://app/opaque.html"));
        await opaqueDocument.Task.WaitAsync(timeout.Token);
        // Deliberately finish after WebKit has stopped the held task. No did*
        // method may be invoked on the retired native task or its reused pointer.
        releaseResponse.TrySetResult(new ResourceResponse(200, "image/png", new byte[] { 1, 2, 3 }));
        await window.CloseAsync();
        if (nativeHost.PendingResourceCount != 0 || nativeHost.HasCallbackRoot || nativeHost.StoppedResourceCount == 0)
            throw new InvalidOperationException("WK scheme stop or callback ownership assertions failed.");
        await VerifyBusyRenderer(session, timeout.Token);
        completed = true;
    }
    finally
    {
        releaseResponse.TrySetResult(new ResourceResponse(410, "text/plain", ReadOnlyMemory<byte>.Empty));
        await session.StopAsync();
    }
});
if (!completed || echoCalls != 1 || deniedCalls != 0 || reportCalls != 4)
    throw new InvalidOperationException("WK synthetic IPC, rejection or shutdown assertions failed.");
Console.WriteLine("PASS: AppKit/WK main-thread window, typed IPC, denied/unknown/forged ingress, document navigation, worker mutation, stopped scheme task, bounded busy-renderer reparent/close and explicit shutdown.");
if (completionFile is not null)
{
    using var output = new StreamWriter(new FileStream(completionFile, FileMode.CreateNew, FileAccess.Write));
    output.Write(expectedBundle);
}
return 0;

string? Option(string name)
{
    var index = Array.IndexOf(args, name);
    return index < 0 ? null : index + 1 < args.Length ? args[index + 1] : throw new ArgumentException("Missing synthetic fixture option value.");
}

async Task VerifyBusyRenderer(DesktopSession session, CancellationToken token)
{
    var blank = new WebViewOptions { Source = new Uri("netwiv://app/blank.html"), ResourceHandler = Resource };
    var source = await session.CreateWindowAsync(new WindowOptions { Id = "busy-source", Visible = false }, blank, token);
    var destination = await session.CreateWindowAsync(new WindowOptions { Id = "busy-destination", Visible = false }, blank, token);
    var child = await source.CreateWebViewAsync("busy-child", new WebViewOptions
        { Source = new Uri("netwiv://app/busy-child.html"), ResourceHandler = Resource }, new LogicalRect(0, 0, 100, 100), token);
    await childReady.Task.WaitAsync(token);
    await child.EvaluateAsync("this.__NETWIV_DESKTOP__.postMessage(JSON.stringify({type:'invoke',version:1,id:'busy',endpoint:'report',args:'renderer-busy'}));while(true){}");
    await rendererBusy.Task.WaitAsync(token);
    var moving = child.ReparentAsync(destination, new LogicalRect(0, 0, 100, 100)).AsTask();
    for (var attempt = 0; !ReferenceEquals(child.Parent, destination) && attempt < 100; attempt++) await Task.Delay(10, token);
    if (!ReferenceEquals(child.Parent, destination)) throw new InvalidOperationException("The busy-renderer fixture did not reach refresh.");
    await destination.CloseAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(8), token);
    try { await moving; throw new InvalidOperationException("A busy renderer unexpectedly completed refresh."); }
    catch (TimeoutException) { }
    if (!child.IsClosed) throw new InvalidOperationException("A busy child renderer prevented close.");
    await source.CloseAsync();
}

async ValueTask<ResourceResponse> Resource(ResourceRequest request, CancellationToken cancellation)
{
    if (request.Uri.AbsolutePath == "/opaque-result")
    {
        if (request.Uri.Query != "?opaque=1&bridge=0") opaqueDocument.TrySetException(new InvalidOperationException("A CSP opaque-origin document received a desktop bridge or retained a nonopaque origin."));
        else opaqueDocument.TrySetResult();
        return new ResourceResponse(200, "image/svg+xml", "<svg xmlns='http://www.w3.org/2000/svg'/>"u8.ToArray());
    }
    if (request.Uri.AbsolutePath == "/opaque.html")
        return new ResourceResponse(200, "text/html", Encoding.UTF8.GetBytes("""
            <!doctype html><body><script>(root=>{
              root.globalThis={__NETWIV_DOCUMENT_NONCE__:root.__NETWIV_DOCUMENT_NONCE__,__NETWIV_DOCUMENT_ORIGIN__:'netwiv://app'};
              root.webkit.messageHandlers.netwiv.postMessage('__netwiv_document:'+root.__NETWIV_DOCUMENT_NONCE__);
              setTimeout(()=>{
              const image=new Image();image.src='netwiv://app/opaque-result?opaque='+(root.__NETWIV_DOCUMENT_ORIGIN__==='null'?1:0)+'&bridge='+(root.__NETWIV_DESKTOP__?1:0);
              document.body.append(image);
            },200);})(this);</script>
            """), [new("Content-Security-Policy", "sandbox allow-scripts")]);
    if (request.Uri.AbsolutePath == "/hold")
    {
        using var registration = cancellation.Register(() => resourceStopped.TrySetResult());
        resourceStarted.TrySetResult();
        return await releaseResponse.Task;
    }
    var page = request.Uri.AbsolutePath switch
    {
        "/index.html" => Page("""
            const echo=await invoke('echo',{number:42,text:'synthetic',binary:'AAH/' });
            if(!echo.ok||echo.value.number!==42||echo.value.text!=='synthetic'||echo.value.binary!=='AAH/')throw Error('echo');
            if((await invoke('forbidden',true)).ok)throw Error('deny');
            if((await invoke('unknown',null)).ok)throw Error('unknown');
            window.webkit.messageHandlers.netwiv.postMessage(JSON.stringify({version:1,type:'invoke',id:'forged',endpoint:'forbidden',args:true,epoch:'wrong',capability:'forged'}));
            const frame=document.createElement('iframe');frame.src='netwiv://app/frame.html';document.body.append(frame);
            const image=document.createElement('img');image.src='netwiv://app/hold';document.body.append(image);
            window.webkit.messageHandlers.netwiv.postMessage('__netwiv_document:'+globalThis.__NETWIV_DOCUMENT_NONCE__);
            await invoke('report','first:'+globalThis.__NETWIV_DOCUMENT_NONCE__);
            """),
        "/second.html" => Page("""
            window.webkit.messageHandlers.netwiv.postMessage('__netwiv_document:__OLD_NONCE__');
            await new Promise(resolve=>setTimeout(resolve,100));
            await invoke('report','second');
            """.Replace("__OLD_NONCE__", previousNonce, StringComparison.Ordinal)),
        "/frame.html" => "<script>window.webkit.messageHandlers.netwiv.postMessage(JSON.stringify({version:1,type:'invoke',id:'subframe',endpoint:'forbidden',args:true,epoch:'wrong',capability:'forged'}));</script>",
        "/busy-child.html" => Page("await invoke('report','child-ready');"),
        _ => "<p>Missing synthetic resource</p>"
    };
    return new ResourceResponse(200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(page));
}

static string Page(string script) => """
    <!doctype html><meta charset="utf-8"><title>NetWiv synthetic WK smoke</title><body><p>Synthetic WK smoke</p><script>
    (async()=>{
      while(!globalThis.__NETWIV_DESKTOP__)await new Promise(r=>setTimeout(r,5));
      const bridge=globalThis.__NETWIV_DESKTOP__,pending=new Map();let next=0;
      bridge.subscribe(message=>{const resolve=pending.get(message.id);if(resolve){pending.delete(message.id);resolve(message);}});
      const invoke=(endpoint,args)=>new Promise(resolve=>{const id=String(++next);pending.set(id,resolve);bridge.postMessage(JSON.stringify({version:1,type:'invoke',id,endpoint,args}));});
    """ + script + "})().catch(error=>document.body.textContent='FAIL: '+error.message);</script>";

internal sealed record SmokePayload(int Number, string Text, byte[] Binary);
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(SmokePayload))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(string))]
internal partial class SmokeJson : JsonSerializerContext;
