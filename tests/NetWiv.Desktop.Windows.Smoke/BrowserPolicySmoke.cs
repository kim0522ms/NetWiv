using System.Collections.Concurrent;
using NetWiv.Desktop;
using NetWiv.Desktop.Windows;

internal static partial class Program
{
    private static void RunBrowserPolicyScenario()
    {
        CheckProfileReservations();
        string root = Path.Combine(Path.GetTempPath(), "netwiv-browser-policy-" + Guid.NewGuid().ToString("N"));
        var backend = new WindowsDesktopBackend();
        var builder = DesktopApplication.CreateBuilder(backend);
        builder.ExitOnLastWindowClose = false;
        using var app = builder.Build();
        Task? work = null;
        try
        {
            try { app.Run(session => { work = Exercise(session); return new ValueTask(work); }); }
            finally { if (work is not null) work.GetAwaiter().GetResult(); }
            PolicyAssert(work is not null, "Browser policy fixture did not start.");
        }
        finally
        {
            // This is only the freshly allocated fixture profile root, after native stop.
            for (int attempt = 0; Directory.Exists(root); attempt++)
            {
                try { Directory.Delete(root, recursive: true); }
                catch (IOException) when (attempt < 99) { Thread.Sleep(50); }
                catch (UnauthorizedAccessException) when (attempt < 99) { Thread.Sleep(50); }
            }
        }

        async Task Exercise(DesktopSession session)
        {
            try
            {
                var defaults = await session.CreateWindowAsync(Window("policy-default"), Options());
                await AssertPolicies(defaults.WebView, true, true);
                await CheckTitleBarOverlay(defaults);
                var extension = Path.Combine(root, "fixture-extension");
                Directory.CreateDirectory(extension);
                File.WriteAllText(Path.Combine(extension, "manifest.json"), """
                    {"manifest_version":3,"name":"Policy fixture","version":"1.0","content_scripts":[
                      {"matches":["https://netwiv.localhost/*"],"js":["probe.js"],"run_at":"document_end"}
                    ]}
                    """);
                File.WriteAllText(Path.Combine(extension, "probe.js"), "document.documentElement.dataset.fixture='loaded';");
                await PolicyReject<NotSupportedException>(async () => await defaults.WebView.AddBrowserExtensionAsync(extension));
                var extensionView = await session.CreateWindowAsync(Window("extension") with { Visible = true },
                    new WebViewOptions
                    {
                        Context = Context("extension", false) with { BrowserExtensionsEnabled = true, FluentScrollbars = true },
                        ResourceHandler = (_, _) => ValueTask.FromResult(new ResourceResponse(200, "text/html",
                            "<!doctype html><title>extension</title><body style='height:300vh'>Synthetic content</body>"u8.ToArray()))
                    });
                await extensionView.WebView.AddBrowserExtensionAsync(extension);
                await extensionView.WebView.NavigateAsync(new Uri(session.LocalAssetBase, "probe.html"));
                using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
                {
                    await ScriptEvaluationSmoke.Ready(extensionView.WebView, "extension", timeout.Token);
                    while (true)
                    {
                        var loaded = await extensionView.WebView.EvaluateScriptAsync(
                            "location.pathname==='/probe.html' && document.documentElement.dataset.fixture==='loaded' && document.documentElement.scrollHeight > innerHeight", timeout.Token);
                        if (loaded.GetBoolean()) break;
                        await Task.Delay(40, timeout.Token);
                    }
                }
                await extensionView.CloseAsync();
                var environment = Context("engine", false) with { BrowserExtensionsEnabled = true, FluentScrollbars = true };
                var restricted = await session.CreateWindowAsync(Window("policy-engine") with { ExcludeFromCapture = true },
                    Options(environment) with { JavaScriptEnabled = false });
                var engine = await session.Dispatcher.InvokeAsync(() => WindowsWindow.ReadBrowserPolicies(restricted.WebView.Host));
                PolicyAssert(!engine.JavaScriptEnabled, "WebView2 ignored the per-view script policy.");
                await PolicyReject<InvalidOperationException>(async () =>
                    await session.CreateWindowAsync(Window("policy-engine-conflict"), Options(environment with { FluentScrollbars = false })));
                await restricted.CloseAsync();
                BrowserContextOptions shared = Context("shared", false);
                var main = await session.CreateWindowAsync(Window("policy-main"), Options(shared, false));
                var child = await main.CreateWebViewAsync("policy-child", Options(shared, true), new(0, 0, 240, 180));
                await AssertPolicies(main.WebView, false, false);
                await AssertPolicies(child, false, true);
                await main.WebView.SetZoomAsync(1.3);
                await child.SetZoomAsync(1.6);
                PolicyAssert(Math.Abs((await main.WebView.GetSnapshotAsync()).ZoomFactor - 1.3) < 0.0001
                    && Math.Abs((await child.GetSnapshotAsync()).ZoomFactor - 1.6) < 0.0001,
                    "Disabling browser zoom hotkeys disabled programmatic or independent sibling zoom.");
                await AssertPolicies(main.WebView, false, false);
                await AssertPolicies(child, false, true);

                await PolicyReject<InvalidOperationException>(async () =>
                    await session.CreateWindowAsync(Window("policy-conflict"), Options(shared with { GeneralAutofillEnabled = true })));
                await PolicyReject<InvalidOperationException>(async () =>
                    await session.CreateWindowAsync(Window("policy-null-conflict"), Options(shared with { GeneralAutofillEnabled = null })));
                await PolicyReject<InvalidOperationException>(async () =>
                    await session.CreateWindowAsync(Window("policy-separator-conflict"), Options() with
                    { ProfileDirectory = Path.Combine(root, shared.ProfileId) + Path.DirectorySeparatorChar }));
                await PolicyReject<InvalidOperationException>(async () =>
                    await main.CreateWebViewAsync("policy-child-conflict", Options(shared with { GeneralAutofillEnabled = true }), new(0, 0, 100, 80)));
                PolicyAssert(session.Windows.Count == 2 && await session.Dispatcher.InvokeAsync(() => backend.OwnedWindowCount) == 2,
                    "Failed conflicting owners leaked windows or removed an earlier reservation.");
                await AssertPolicies(main.WebView, false, false);
                await AssertPolicies(child, false, true);
                string sharedDirectory = Path.GetFullPath(Path.Combine(root, shared.ProfileId));
                SemaphoreSlim sharedCommit = backend.ReserveProfile(sharedDirectory, "\0\0autofill:off");
                await sharedCommit.WaitAsync();
                Task<DesktopWindow> creatingSibling = session.CreateWindowAsync(Window("policy-compatible"), Options(shared)).AsTask();
                try
                {
                    await WaitForPolicyWait();
                    await AssertPolicies(main.WebView, false, false);
                    await AssertPolicies(child, false, true);
                }
                finally { sharedCommit.Release(); backend.ReleaseProfile(sharedDirectory); }
                var sibling = await creatingSibling;
                await AssertPolicies(sibling.WebView, false, true);
                await AssertPolicies(main.WebView, false, false);
                await AssertPolicies(child, false, true);
                await sibling.CloseAsync();

                var isolated = await session.CreateWindowAsync(Window("policy-isolated"), Options(Context("isolated", true), false));
                await AssertPolicies(isolated.WebView, true, false);
                await AssertPolicies(main.WebView, false, false);
                await isolated.CloseAsync();

                // A fresh controller can reset the engine's profile setting. Null does
                // not write it or promise that a retired controller's value is persisted.
                await main.CloseAsync();
                PolicyAssert(child.IsClosed, "Closing the policy parent retained its child.");
                var retained = await session.CreateWindowAsync(Window("policy-retained"), Options(shared with { GeneralAutofillEnabled = null }));
                var reopened = await session.Dispatcher.InvokeAsync(() => WindowsWindow.ReadBrowserPolicies(retained.WebView.Host));
                PolicyAssert(reopened.GeneralAutofillEnabled is not null && reopened.ZoomHotkeysEnabled,
                    "Null-policy reopen did not expose actual native settings with default zoom hotkeys.");
                await retained.CloseAsync();
                var changed = await session.CreateWindowAsync(Window("policy-changed"), Options(shared with { GeneralAutofillEnabled = true }));
                await AssertPolicies(changed.WebView, true, true);
                await changed.CloseAsync();

                await CheckFailedCreationRollback(session);
                await CheckRevokedPolicyWait(session);
                await CheckConcurrentCreation(session);
                await defaults.CloseAsync();
                PolicyAssert(session.Windows.Count == 0 && await session.Dispatcher.InvokeAsync(() => backend.OwnedWindowCount) == 0,
                    "Browser policy shutdown retained native owners.");
            }
            finally { await session.StopAsync(); }

            async Task CheckFailedCreationRollback(DesktopSession current)
            {
                // Exercise the raw backend failure after settings are applied. The core
                // rejects relative Source earlier; the backend must still undo native policy.
                // Its rollback reads the restored live setting before controller teardown;
                // the later new-controller default alone would not establish restoration.
                var callbacks = new WebViewCallbacks
                {
                    CommitDocument = (_, _, _) => DocumentActivation.Deferred,
                    MessageReceived = _ => { }, InvalidateDocument = () => { }, Closed = () => { }
                };
                BrowserContextOptions rollback = Context("rollback", false);
                await PolicyReject<InvalidOperationException>(async () => await backend.CreateWindowAsync(Window("policy-raw-invalid"),
                    Options(rollback) with { Source = new Uri("relative.html", UriKind.Relative) }, callbacks));
                var after = await current.CreateWindowAsync(Window("policy-after-failure"), Options(rollback with { GeneralAutofillEnabled = null }));
                await AssertPolicies(after.WebView, true, true);
                await after.CloseAsync();
            }

            async Task CheckRevokedPolicyWait(DesktopSession current)
            {
                BrowserContextOptions waiting = Context("waiting", false);
                string directory = Path.GetFullPath(Path.Combine(root, waiting.ProfileId));
                SemaphoreSlim commit = backend.ReserveProfile(directory, "\0\0autofill:off");
                await commit.WaitAsync();
                try
                {
                    using var revoked = new CancellationTokenSource();
                    Task<DesktopWindow> pending;
                    using (UiExecutionContext.Constrain(() => !revoked.IsCancellationRequested, revoked.Token))
                        pending = current.CreateWindowAsync(Window("policy-revoked-waiter"), Options(waiting)).AsTask();
                    // The commit gate stays unavailable until cancellation has unwound
                    // creation. No revoked waiter may depend on a future release to finish.
                    await WaitForPolicyWait();
                    revoked.Cancel();
                    await PolicyReject<OperationCanceledException>(async () => await pending.WaitAsync(TimeSpan.FromSeconds(20)));
                }
                finally { commit.Release(); backend.ReleaseProfile(directory); }
                var clean = await current.CreateWindowAsync(Window("policy-after-revocation"), Options(waiting with { GeneralAutofillEnabled = null }));
                await AssertPolicies(clean.WebView, true, true);
                await clean.CloseAsync();
            }

            async Task CheckConcurrentCreation(DesktopSession current)
            {
                BrowserContextOptions racing = Context("racing", false);
                var outcomes = await Task.WhenAll(Attempt("policy-race-off", false), Attempt("policy-race-on", true));
                PolicyAssert(outcomes.Count(window => window is not null) == 1, "Contradictory concurrent profile policies both reached native owners.");
                DesktopWindow winner = outcomes.Single(window => window is not null)!;
                await AssertPolicies(winner.WebView, winner.Id.EndsWith("on", StringComparison.Ordinal), true);
                await winner.CloseAsync();

                async Task<DesktopWindow?> Attempt(string id, bool enabled)
                {
                    try { return await current.CreateWindowAsync(Window(id), Options(racing with { GeneralAutofillEnabled = enabled })); }
                    catch (InvalidOperationException error) when (error.Message.Contains("already open", StringComparison.Ordinal)) { return null; }
                }
            }

            async Task AssertPolicies(DesktopWebView view, bool autofill, bool zoom)
            {
                var actual = await session.Dispatcher.InvokeAsync(() => WindowsWindow.ReadBrowserPolicies(view.Host));
                PolicyAssert(actual.GeneralAutofillEnabled == autofill && actual.ZoomHotkeysEnabled == zoom,
                    $"Actual native browser settings differ for owned view {view.Id}: autofill expected={autofill} actual={actual.GeneralAutofillEnabled}; zoom hotkeys expected={zoom} actual={actual.ZoomHotkeysEnabled}.");
            }

            async Task WaitForPolicyWait()
            {
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                while (await session.Dispatcher.InvokeAsync(() => backend.PendingBrowserPolicyCount) != 1)
                {
                    PolicyAssert(elapsed.Elapsed < TimeSpan.FromSeconds(15), "The native controller did not reach the blocked policy commit.");
                    await Task.Delay(20);
                }
            }
        }

        BrowserContextOptions Context(string id, bool? autofill) => new()
        { Ephemeral = false, Directory = root, ProfileId = id, GeneralAutofillEnabled = autofill };
        static WindowOptions Window(string id) => new() { Id = id, Visible = false, InitiallyFocused = false };
        static WebViewOptions Options(BrowserContextOptions? context = null, bool? zoom = null) => new()
        { Source = new Uri("about:blank"), Context = context, ZoomHotkeysEnabled = zoom };
    }

    private static void CheckProfileReservations()
    {
        var first = new WindowsDesktopBackend();
        var second = new WindowsDesktopBackend();
        string path = Path.Combine(Path.GetTempPath(), "netwiv-reservation-" + Guid.NewGuid().ToString("N"));
        SemaphoreSlim gate = first.ReserveProfile(path, "initial");
        SemaphoreSlim shared = second.ReserveProfile(path.ToUpperInvariant(), "initial");
        try
        {
            PolicyAssert(ReferenceEquals(gate, shared), "Matching process-wide owners did not share their commit gate.");
            try { second.ReserveProfile(path, "conflicting"); throw new Exception("Conflicting process-wide reservation succeeded."); }
            catch (InvalidOperationException) { }
            first.ReleaseProfile(path);
            try { first.ReserveProfile(path, "conflicting"); throw new Exception("A failed reserve removed another owner's reservation."); }
            catch (InvalidOperationException) { }
        }
        finally { second.ReleaseProfile(path); }
        first.ReserveProfile(path, "replacement"); first.ReleaseProfile(path);

        var acquired = new ConcurrentBag<(WindowsDesktopBackend Backend, string Key)>();
        var attempts = Enumerable.Range(0, 32).Select(index => Task.Run(() =>
        {
            var backend = new WindowsDesktopBackend();
            string key = index % 2 == 0 ? "on" : "off";
            try { backend.ReserveProfile(path, key); acquired.Add((backend, key)); }
            catch (InvalidOperationException) { }
        })).ToArray();
        Task.WhenAll(attempts).GetAwaiter().GetResult();
        PolicyAssert(acquired.Count > 0 && acquired.Select(owner => owner.Key).Distinct().Count() == 1,
            "Concurrent backend reservations admitted contradictory profile policies.");
        foreach (var owner in acquired) owner.Backend.ReleaseProfile(path);
        first.ReserveProfile(path, "after-race"); first.ReleaseProfile(path);
    }

    private static void PolicyAssert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static async Task PolicyReject<T>(Func<Task> operation) where T : Exception
    {
        try { await operation(); }
        catch (T) { return; }
        throw new InvalidOperationException("Expected browser policy rejection: " + typeof(T).Name);
    }
}
