using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using NetWiv.Desktop;
using NetWiv.Desktop.Bindings;
using NetWiv.Desktop.Assets;
using NetWiv.Desktop.Services;
using NetWiv.Desktop.Windows;

internal static partial class Program
{
    private static void RunExpandedScenario()
    {
        var backend = new WindowsDesktopBackend();
        var builder = DesktopApplication.CreateBuilder(backend);
        builder.ExitOnLastWindowClose = false;
        var bindings = new DesktopGuestBindings(new DesktopBindingOptions
        {
            ApplicationName = "NetWiv native feature smoke",
            CreateServices = dispatcher => new WindowsDesktopServices(dispatcher)
        });
        bindings.Register(builder.Endpoints);
        builder.Lifecycles.Add(bindings);
        var reports = Channel.CreateUnbounded<string>();
        var leaseStarted = Signal();
        var releaseLease = Signal();
        var leaseRejected = Signal();
        int opaqueCalls = 0;
        DesktopSession? currentSession = null;
        builder.Endpoints.Add("feature-report", SmokeJson.Default.String, SmokeJson.Default.String, (value, _, _) =>
        { reports.Writer.TryWrite(value); return ValueTask.FromResult(value); });
        builder.Endpoints.Add("feature-opaque", SmokeJson.Default.String, SmokeJson.Default.String, (value, _, _) =>
        { Interlocked.Increment(ref opaqueCalls); return ValueTask.FromResult(value); });
        builder.Endpoints.Add("feature-lease", SmokeJson.Default.String, SmokeJson.Default.String, async (_, context, _) =>
        {
            try
            {
                await currentSession!.InvokeForDocumentAsync(context, async window =>
                {
                    leaseStarted.TrySetResult();
                    await releaseLease.Task.ConfigureAwait(false);
                    await window.Host.SetTitleAsync("Revoked guest mutation");
                });
                reports.Writer.TryWrite("FAIL: revoked lease mutated a window");
            }
            catch (OperationCanceledException) { leaseRejected.TrySetResult(); }
            return "lease-finished";
        });
        foreach (string endpoint in new[] { "feature-report", "feature-opaque", "feature-lease", "desktop.app.info", "desktop.window.info", "desktop.window.title", "desktop.image.create", "desktop.image.info", "desktop.resource.close" })
            builder.Permissions.AllowLocal(endpoint);
        string profileRoot = Path.Combine(Path.GetTempPath(), "netwiv-feature-smoke-" + Guid.NewGuid().ToString("N"));
        var context = new BrowserContextOptions { Ephemeral = false, Directory = profileRoot, ProfileId = "shared" };
        using DesktopApplication app = builder.Build();
        try
        {
            app.Run(async session =>
            {
                currentSession = session;
                try
                {
                    DesktopWindow main = await session.CreateWindowAsync(new WindowOptions { Id = "feature-main", Visible = false }, FeatureOptions("primary.html", context));
                    string token = await ReadFeatureReport(reports.Reader, "token:");
                    await ReadFeatureReport(reports.Reader, "primary-ready");
                    await leaseStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    IReadOnlyList<DesktopMonitor> monitors = await session.GetMonitorsAsync();
                    if (monitors.Count == 0 || !monitors.Any(monitor => monitor.Primary) || monitors.Any(monitor => monitor.Size.Width <= 0 || monitor.ScaleFactor <= 0))
                        throw new InvalidOperationException("Native monitor snapshot was invalid.");
                    DesktopMonitor currentMonitor = await session.GetCurrentMonitorAsync(main) ?? throw new InvalidOperationException("The native window had no current monitor.");
                    PhysicalPoint center = new(currentMonitor.Position.X + currentMonitor.Size.Width / 2, currentMonitor.Position.Y + currentMonitor.Size.Height / 2);
                    if ((await session.GetMonitorFromPointAsync(center))?.Id != currentMonitor.Id || await session.GetMonitorFromPointAsync(new PhysicalPoint(int.MaxValue, int.MaxValue)) is not null)
                        throw new InvalidOperationException("Native monitor point lookup did not preserve containing/null semantics.");
                    await main.SetVisibleAsync(true);
                    await session.HideAsync();
                    if ((await main.GetSnapshotAsync()).Visible) throw new InvalidOperationException("Application hide did not reach Windows.");
                    await session.ShowAsync();
                    if (!(await main.GetSnapshotAsync()).Visible) throw new InvalidOperationException("Application show did not restore visible windows.");
                    await main.SetVisibleAsync(false);
                    DesktopWindow foreign = await session.CreateWindowAsync(new WindowOptions { Id = "foreign", Visible = false }, FeatureOptions("foreign.html?token=" + token, context));
                    await ReadFeatureReport(reports.Reader, "foreign-denied");
                    await foreign.CloseAsync();
                    DesktopWindow destination = await session.CreateWindowAsync(new WindowOptions { Id = "destination", Visible = false }, FeatureOptions("blank.html"));
                    DesktopWindow owned = await session.CreateWindowAsync(new WindowOptions { Id = "owned", Visible = false }, FeatureOptions("blank.html", context));
                    await owned.SetOwnerAsync(destination);
                    if (SmokeNative.GetWindow(((INativeWindowHandle)owned.Host).Handle, 4) != ((INativeWindowHandle)destination.Host).Handle) throw new InvalidOperationException("Native owner relation was not applied.");
                    DesktopWebView child = await main.CreateWebViewAsync("feature-child", FeatureOptions("child.html"), new LogicalRect(4.5, 6.5, 220, 120));
                    await ReadFeatureReport(reports.Reader, "child:feature-main");
                    await child.SetBoundsAsync(new LogicalRect(8.5, 10.5, 240.5, 140.5));
                    await child.SetVisibleAsync(false);
                    await child.SetVisibleAsync(true);
                    await child.ReparentAsync(destination, new LogicalRect(1, 2, 250, 150));
                    if (!ReferenceEquals(child.Parent, destination)) throw new InvalidOperationException("Child parent did not commit.");
                    await child.EvaluateAsync(FeatureReportScript("const info=await client.invoke(defineEndpoint('desktop.app.info'),{}); await report('child:'+info.windowId);"));
                    await ReadFeatureReport(reports.Reader, "child:destination");
                    await main.NavigateAsync(new Uri(session.LocalAssetBase, "after.html"));
                    await ReadFeatureReport(reports.Reader, "old-resource-denied");
                    releaseLease.TrySetResult();
                    await leaseRejected.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    if (await main.WebView.GetSupportedBrowsingDataAsync() != BrowsingDataKinds.All) throw new InvalidOperationException("WebView2 profile clearing was unavailable.");
                    await main.WebView.ClearBrowsingDataAsync(BrowsingDataKinds.All);
                    await main.WebView.EvaluateAsync(FeatureReportScript("if(localStorage.getItem('marker')!==null || document.cookie.includes('netwiv-smoke=')) throw 'data remained'; const dbs=await indexedDB.databases(); if(dbs.some(db=>db.name==='netwiv-smoke')) throw 'IndexedDB remained'; await report('data-cleared');"));
                    await ReadFeatureReport(reports.Reader, "data-cleared");
                    await main.CloseAsync();
                    if (child.IsClosed) throw new InvalidOperationException("The previous parent closed a reparented child.");
                    await child.SetZoomAsync(1.1);
                    await destination.CloseAsync();
                    if (!child.IsClosed) throw new InvalidOperationException("The owning parent did not close its child.");
                    if (!owned.IsClosed) throw new InvalidOperationException("The native owner did not close its owned window.");
                    await VerifyBlockingResourceCancellation(session);
                    await VerifyGrantedHtmlSandbox(session, reports.Reader);
                    await VerifyOpaqueMainFrame(session, () => Volatile.Read(ref opaqueCalls));
                    await VerifyUnresponsiveReparentClose(session, reports.Reader);
                    WeakReference retired = await CreateRetiredHostAsync(session, context);
                    // Close completion and release of WebView2 callbacks are separate UI turns.
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    while (retired.IsAlive)
                    {
                        if (deadline.IsCancellationRequested)
                            throw new InvalidOperationException("A completed native creation retained its closed host.");
                        await session.Dispatcher.InvokeAsync(() => true).AsTask().WaitAsync(deadline.Token);
                        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                    }
                }
                finally { releaseLease.TrySetResult(); await session.StopAsync(); }
            });
        }
        finally
        {
            // This directory contains only this test's synthetic browser data. A delayed
            // engine may still hold it; leave it alone in that case.
            try { if (Directory.Exists(profileRoot)) Directory.Delete(profileRoot, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task<string> ReadFeatureReport(ChannelReader<string> reader, string expected)
    {
        string value = await reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        if (!value.StartsWith(expected, StringComparison.Ordinal)) throw new InvalidOperationException("Native feature guest assertion: " + value + " (expected " + expected + ")");
        return value[expected.Length..];
    }

    private static WebViewOptions FeatureOptions(string path, BrowserContextOptions? context = null) => new()
    {
        LocalPath = path,
        Context = context,
        UserAgent = "NetWiv-Smoke/1.0",
        BackgroundColor = new RgbaColor(12, 24, 36),
        ResourceHandler = (request, _) =>
        {
            if (FrontendAssets.TryGetValue(request.Uri.AbsolutePath, out byte[]? module)) return ValueTask.FromResult(new ResourceResponse(200, "text/javascript", module));
            string body = request.Uri.AbsolutePath switch
            {
                "/primary.html" => "if(navigator.userAgent!=='NetWiv-Smoke/1.0') throw 'initial user agent'; const info=await client.invoke(defineEndpoint('desktop.window.info'),{}); if(info.snapshot.clientSize.width<=0) throw 'window snapshot'; await client.invoke(defineEndpoint('desktop.window.title'),{title:'Guest native title'}); localStorage.setItem('marker','shared'); document.cookie='netwiv-smoke=1;path=/'; await new Promise((resolve,reject)=>{const r=indexedDB.open('netwiv-smoke',1); r.onsuccess=()=>{r.result.close();resolve();};r.onerror=()=>reject(r.error);}); const image=await client.invoke(defineEndpoint('desktop.image.create'),{width:1,height:1,rgba:'AQIDBA=='}); localStorage.setItem('old-image',image.token); await report('token:'+image.token); await report('primary-ready'); void client.invoke(defineEndpoint('feature-lease'),'').catch(()=>{});",
                "/foreign.html" => "if(localStorage.getItem('marker')!=='shared') throw 'shared context'; const token=new URL(location.href).searchParams.get('token'); let denied=false; try{await client.invoke(defineEndpoint('desktop.image.info'),{token});}catch{denied=true;} if(!denied) throw 'foreign resource accepted'; await report('foreign-denied');",
                "/child.html" => "if(localStorage.getItem('marker')!==null) throw 'ephemeral context leaked'; const info=await client.invoke(defineEndpoint('desktop.app.info'),{}); await report('child:'+info.windowId);",
                "/after.html" => "const token=localStorage.getItem('old-image'); let denied=false; try{await client.invoke(defineEndpoint('desktop.image.info'),{token});}catch{denied=true;} if(!denied) throw 'revoked resource accepted'; await report('old-resource-denied');",
                _ => ""
            };
            string html = "<!doctype html><title>Feature smoke</title><script type=module>" + FeatureModule(body) + "</script>";
            return ValueTask.FromResult(new ResourceResponse(200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(html)));
        }
    };

    private static string FeatureModule(string body) => "import {connectDesktopClient,defineEndpoint} from '/netwiv-desktop.js'; const client=await connectDesktopClient(); const report=value=>client.invoke(defineEndpoint('feature-report'),value); try{" + body + "}catch(error){await report('FAIL:'+String(error));}";
    private static string FeatureReportScript(string body) => "void(async()=>{const {connectDesktopClient,defineEndpoint}=await import('/netwiv-desktop.js'); const client=await connectDesktopClient(); const report=value=>client.invoke(defineEndpoint('feature-report'),value); try{" + body + "}catch(error){await report('FAIL:'+String(error));}})();";

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> CreateRetiredHostAsync(DesktopSession session, BrowserContextOptions context)
    {
        DesktopWindow window = await session.CreateWindowAsync(new WindowOptions { Id = "collectable", Visible = false }, FeatureOptions("blank.html", context));
        var reference = new WeakReference(window.Host);
        await window.CloseAsync();
        return reference;
    }

    private static async Task VerifyBlockingResourceCancellation(DesktopSession session)
    {
        var started = Signal();
        var cancellationStarted = Signal();
        using var releaseCancellation = new ManualResetEventSlim();
        DesktopWindow window = await session.CreateWindowAsync(new WindowOptions { Id = "blocking-cancellation", Visible = false }, new WebViewOptions
        {
            ResourceHandler = async (_, cancellation) =>
            {
                using var registration = cancellation.Register(() => { cancellationStarted.TrySetResult(); releaseCancellation.Wait(); });
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellation).ConfigureAwait(false);
                return new ResourceResponse(200, "text/html", ReadOnlyMemory<byte>.Empty);
            }
        });
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await window.CloseAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            await cancellationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await session.Dispatcher.InvokeAsync(() => true).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { releaseCancellation.Set(); }
    }

    private static async Task VerifyGrantedHtmlSandbox(DesktopSession session, ChannelReader<string> reports)
    {
        string path = Path.Combine(Path.GetTempPath(), "netwiv-sandbox-" + Guid.NewGuid().ToString("N") + ".html");
        await File.WriteAllTextAsync(path, "<!doctype html><h1>Synthetic untrusted HTML</h1><script>parent.postMessage('untrusted-script-ran','*'); const timer=setInterval(()=>{const b=globalThis.__NETWIV_DESKTOP__; if(!b)return; clearInterval(timer); b.postMessage(JSON.stringify({type:'invoke',version:1,id:'untrusted',endpoint:'feature-report',args:'FAIL: granted HTML executed'}));},5);</script>");
        using var lifetime = new CancellationTokenSource();
        using var files = new FileAssetRegistry(session.LocalAssetBase);
        using FileAssetLease grant = files.Grant(path, lifetime.Token);
        try
        {
            DesktopWindow window = await session.CreateWindowAsync(new WindowOptions { Id = "sandbox-parent", Visible = false }, new WebViewOptions
            {
                ResourceHandler = (request, cancellation) =>
                {
                    if (files.Handles(request.Uri)) return files.HandleStreamAsync(request, cancellation);
                    if (FrontendAssets.TryGetValue(request.Uri.AbsolutePath, out byte[]? module)) return ValueTask.FromResult(new ResourceResponse(200, "text/javascript", module));
                    string body = "let ran=false; addEventListener('message',event=>{if(event.data==='untrusted-script-ran')ran=true;}); const frame=document.createElement('iframe'); const loaded=new Promise(resolve=>frame.onload=resolve); frame.src='" + grant.Uri.AbsolutePath + "'; document.body.append(frame); await loaded; let opaque=false; try{opaque=frame.contentDocument===null;}catch{opaque=true;} if(!opaque) throw 'granted HTML retained local origin'; await new Promise(resolve=>{function barrier(e){if(e.source===window&&e.data==='sandbox-drained'){removeEventListener('message',barrier);resolve();}}addEventListener('message',barrier);window.postMessage('sandbox-drained','*');}); if(ran)throw 'granted HTML script ran'; await report('sandbox-enforced');";
                    return ValueTask.FromResult(new ResourceResponse(200, "text/html", Encoding.UTF8.GetBytes("<!doctype html><body><script type=module>" + FeatureModule(body) + "</script>")));
                }
            });
            await ReadFeatureReport(reports, "sandbox-enforced");
            await window.CloseAsync();
        }
        finally { lifetime.Cancel(); File.Delete(path); }
    }

    private static async Task VerifyOpaqueMainFrame(DesktopSession session, Func<int> calls)
    {
        var attested = Signal();
        DesktopWindow window = await session.CreateWindowAsync(new WindowOptions { Id = "opaque-mainframe" }, new WebViewOptions
        {
            ResourceHandler = (request, _) =>
            {
                if (request.Uri.AbsolutePath == "/opaque-status")
                {
                    if (request.Uri.Query == "?origin=null" && request.Headers.Any(header => header.Key.Equals("Origin", StringComparison.OrdinalIgnoreCase) && header.Value == "null")) attested.TrySetResult();
                    return ValueTask.FromResult(new ResourceResponse(200, "text/plain", Encoding.UTF8.GetBytes("ok"), [new("Access-Control-Allow-Origin", "*")]));
                }
                const string html = "<!doctype html><h1>Opaque sandbox</h1><script>const real=this;Object.prototype.toJSON=function(){if(Object.hasOwn(this,'nonce')&&Object.hasOwn(this,'origin'))return {nonce:real.__NETWIV_DOCUMENT_NONCE__,origin:location.origin,href:location.href};return this;};const forged={addEventListener:real.addEventListener.bind(real),dispatchEvent:real.dispatchEvent.bind(real)};Object.defineProperties(forged,{__NETWIV_DOCUMENT_NONCE__:{value:real.__NETWIV_DOCUMENT_NONCE__},__NETWIV_DOCUMENT_ORIGIN__:{value:location.origin},__NETWIV_NATIVE_POST__:{value:real.__NETWIV_NATIVE_POST__}});globalThis=forged;function probe(){const bridge=real.__NETWIV_DESKTOP__??forged.__NETWIV_DESKTOP__;if(bridge)bridge.postMessage(JSON.stringify({type:'invoke',version:1,id:'opaque',endpoint:'feature-opaque',args:'must be denied'}));}addEventListener('netwiv:desktop-ready',probe);probe();addEventListener('load',()=>{probe();fetch('/opaque-status?origin='+encodeURIComponent(real.origin));},{once:true});</script>";
                return ValueTask.FromResult(new ResourceResponse(200, "text/html", Encoding.UTF8.GetBytes(html),
                    [new("Content-Security-Policy", "sandbox allow-scripts; default-src 'none'; script-src 'unsafe-inline'; connect-src https://netwiv.localhost")]));
            }
        });
        await attested.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await session.Dispatcher.InvokeSystemAsync(() => true);
        if (calls() != 0 || !window.WebView.DocumentLifetime.IsCancellationRequested) throw new InvalidOperationException("An opaque main frame activated or invoked an explicitly AllowLocal endpoint.");
        await window.CloseAsync();
    }

    private static async Task VerifyUnresponsiveReparentClose(DesktopSession session, ChannelReader<string> reports)
    {
        DesktopWindow source = await session.CreateWindowAsync(new WindowOptions { Id = "busy-source", Visible = false }, FeatureOptions("blank.html"));
        DesktopWindow destination = await session.CreateWindowAsync(new WindowOptions { Id = "busy-destination", Visible = false }, FeatureOptions("blank.html"));
        DesktopWebView child = await source.CreateWebViewAsync("busy-child", FeatureOptions("child.html"), new LogicalRect(0, 0, 100, 100));
        await ReadFeatureReport(reports, "child:busy-source");
        // Stall only this fixture's isolated renderer after proving it entered the script.
        await child.EvaluateAsync("globalThis.__NETWIV_DESKTOP__.postMessage(JSON.stringify({type:'invoke',version:1,id:'busy',endpoint:'feature-report',args:'renderer-busy'}));while(true){}");
        await ReadFeatureReport(reports, "renderer-busy");
        Task moving = child.ReparentAsync(destination, new LogicalRect(0, 0, 100, 100)).AsTask();
        using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
            while (!ReferenceEquals(child.Parent, destination) && !moving.IsCompleted) await Task.Delay(10, deadline.Token);
        if (!ReferenceEquals(child.Parent, destination)) throw new InvalidOperationException("The renderer fixture did not reach document refresh.");
        await destination.CloseAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(8));
        try { await moving; throw new InvalidOperationException("An unresponsive renderer completed document refresh."); }
        catch (TimeoutException) { }
        if (!child.IsClosed) throw new InvalidOperationException("An unresponsive child prevented native close.");
        await source.CloseAsync();
    }
}
