using System.Threading.Channels;
using NetWiv.Desktop;
using NetWiv.Desktop.Windows;
using NetWiv.Desktop.Windows.Interop;

internal static partial class Program
{
    private static void RunFocusPolicyScenario()
    {
        var reports = Channel.CreateUnbounded<string>();
        var backend = new WindowsDesktopBackend();
        var builder = DesktopApplication.CreateBuilder(backend);
        builder.Endpoints.Add("input-report", SmokeJson.Default.String, SmokeJson.Default.String, (value, _, _) =>
        { reports.Writer.TryWrite(value); return ValueTask.FromResult(value); });
        builder.Permissions.AllowLocal("input-report");
        using DesktopApplication app = builder.Build();
        Task startupTask = Task.CompletedTask;
        try { app.Run(session => new ValueTask(startupTask = Exercise(session))); }
        finally { startupTask.GetAwaiter().GetResult(); }

        async Task Exercise(DesktopSession session)
        {
            try
            {
                DesktopWindow active = await session.CreateWindowAsync(new() { Id = "focus-active", Width = 700, Height = 500 }, InputOptions("active"));
                await ReadInputReport(reports.Reader, "active:ready");
                nint activeHandle = ((INativeWindowHandle)active.Host).Handle;
                await NativeDragFixture.OnSourceThread(() => NativeDragFixture.ActivateOwnedWindow(activeHandle));
                await ActivateFocusWindow(active, "sentinel startup");
                int unexpectedBlur = 0;
                active.Changed += change =>
                {
                    if (change.Kind == WindowEventKind.FocusChanged && !change.Snapshot.Focused) unexpectedBlur++;
                };
                foreach (var state in new[] { WindowState.Normal, WindowState.Fullscreen, WindowState.Minimized })
                {
                    var report = "background-" + state;
                    DesktopWindow background = await session.CreateWindowAsync(new()
                    { Id = "focus-background", InitiallyFocused = false, State = state, Width = 450, Height = 300 }, InputOptions(report));
                    await ReadInputReport(reports.Reader, report + ":ready");
                    var snapshot = await background.GetSnapshotAsync();
                    if (snapshot.Focused || snapshot.State != state || snapshot.Focusable != true || !snapshot.Enabled)
                        throw new InvalidOperationException("Initial focus suppression changed window state or focusability: " + state);
                    await CheckForeground(session, activeHandle, "initial " + state);
                    await background.CloseAsync();
                }
                foreach (var visible in new[] { true, false })
                {
                    try
                    {
                        await session.CreateWindowAsync(new() { Id = "focus-max-rejected", InitiallyFocused = false, State = WindowState.Maximized, Visible = visible });
                        throw new InvalidOperationException("Nonactivating maximize was silently accepted.");
                    }
                    catch (NotSupportedException) { }
                    await CheckForeground(session, activeHandle, "rejected initial maximize");
                }
                foreach (var rejectedOptions in new[]
                {
                    new WindowOptions { Id = "focus-rejected-state", Visible = false, State = WindowState.Maximized },
                    new WindowOptions { Id = "focus-rejected-state", Visible = false, State = WindowState.Minimized }
                })
                {
                    try { await session.CreateWindowAsync(rejectedOptions); throw new InvalidOperationException("Unsupported hidden presentation was accepted."); }
                    catch (NotSupportedException) { }
                    await CheckForeground(session, activeHandle, "rejected hidden presentation");
                }
                DesktopWindow hidden = await session.CreateWindowAsync(new()
                { Id = "focus-hidden", Visible = false, State = WindowState.Fullscreen }, InputOptions("hidden"));
                await ReadInputReport(reports.Reader, "hidden:ready");
                if ((await hidden.GetSnapshotAsync()).Visible) throw new InvalidOperationException("A hidden initial window became visible.");
                await CheckForeground(session, activeHandle, "hidden creation");
                await hidden.CloseAsync();
                DesktopWindow disabled = await session.CreateWindowAsync(new()
                { Id = "focus-disabled", Enabled = false }, InputOptions("disabled"));
                await ReadInputReport(reports.Reader, "disabled:ready");
                await CheckForeground(session, activeHandle, "disabled creation");
                await disabled.CloseAsync();
                if (unexpectedBlur != 0) throw new InvalidOperationException("Nonactivating creation transiently blurred the active window.");
                if (await session.Dispatcher.InvokeAsync(() => backend.OwnedWindowCount) != 1)
                    throw new InvalidOperationException("Rejected creation retained a native window owner.");

                await active.WebView.FocusAsync(WebViewFocusDirection.Next);
                await active.WebView.EvaluateAsync(InputReportScript("before-default-child"));
                await ReadInputReport(reports.Reader, "before-default-child:first:true");
                nint beforeChildFocus = await session.Dispatcher.InvokeAsync(NativeMethods.GetFocus);
                await CheckForeground(session, activeHandle, "default child creation prerequisite");
                DesktopWebView first = await active.CreateWebViewAsync("focus-default-child", InputOptions("first"), new(10, 10, 250, 180));
                await ReadInputReport(reports.Reader, "first:ready");
                await active.WebView.EvaluateAsync(InputReportScript("active"));
                string afterChildReport = await reports.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));
                var native = await session.Dispatcher.InvokeAsync(() =>
                {
                    nint focus = NativeMethods.GetFocus();
                    nint child = ((INativeWindowHandle)first.Host).Handle;
                    bool childFocused = false;
                    for (int depth = 0; focus != 0 && depth < 64; depth++, focus = NativeMethods.GetAncestor(focus, 1))
                        if (focus == child) { childFocused = true; break; }
                    return (OwnedForeground: NativeMethods.GetForegroundWindow() == activeHandle,
                        UnchangedFocus: NativeMethods.GetFocus() == beforeChildFocus, ChildFocused: childFocused);
                });
                if (afterChildReport != "active:first:true" || !native.OwnedForeground || !native.UnchangedFocus || native.ChildFocused)
                {
                    throw new InvalidOperationException("Initial child focus observation: " + afterChildReport
                        + "; owned foreground=" + native.OwnedForeground + "; native focus unchanged=" + native.UnchangedFocus
                        + "; native focus inside child=" + native.ChildFocused + "; native snapshot focused=" + (await active.GetSnapshotAsync()).Focused);
                }
                DesktopWebView selected = await active.CreateWebViewAsync("focus-selected-child", InputOptions("selected"), new(280, 10, 250, 180), initiallyFocused: true);
                await ReadInputReport(reports.Reader, "selected:ready");
                await selected.EvaluateAsync(FocusReport("selected"));
                await ReadInputReport(reports.Reader, "selected:focus:true");
                await selected.FocusAsync(WebViewFocusDirection.Next);
                await selected.EvaluateAsync(FocusInputSetup(policy: false));
                await ReadInputReport(reports.Reader, "sentinel-input-ready");
                ValueTask revokedFocus = await session.Dispatcher.InvokeAsync(() =>
                {
                    bool current = true;
                    using var scope = UiExecutionContext.Constrain(() => current, CancellationToken.None);
                    ValueTask pending = active.SetFocusableAsync(false);
                    current = false;
                    return pending;
                });
                try { await revokedFocus; throw new InvalidOperationException("Revoked focus policy mutation reached native state."); }
                catch (OperationCanceledException) { }
                if ((await active.GetSnapshotAsync()).Focusable != true) throw new InvalidOperationException("A revoked caller changed focusability.");

                DesktopWindow policy = await session.CreateWindowAsync(new()
                { Id = "focus-policy", Focusable = false, Width = 600, Height = 400 }, InputOptions("policy", ExternalDropMode.NativeFiles));
                await ReadInputReport(reports.Reader, "policy:ready");
                await policy.WebView.EvaluateAsync(FocusReport("initial-policy"));
                await ReadInputReport(reports.Reader, "initial-policy:focus:false");
                await policy.WebView.EvaluateAsync(FocusInputSetup(policy: true));
                await ReadInputReport(reports.Reader, "policy-input-ready");
                if (!(await policy.GetCapabilitiesAsync()).HasFlag(WindowCapabilities.Focusable)) throw new InvalidOperationException("Missing focusability capability.");
                nint policyHandle = ((INativeWindowHandle)policy.Host).Handle;
                uint originalStyle = await session.Dispatcher.InvokeAsync(() => unchecked((uint)NativeMethods.GetWindowLongPtr(policyHandle, -20)));
                var policySnapshot = await policy.GetSnapshotAsync();
                if (policySnapshot.Focusable != false || !policySnapshot.Enabled || policySnapshot.Focused)
                    throw new InvalidOperationException("Focusability was substituted with disabled state.");
                await RejectFocus(() => policy.FocusAsync());
                await RejectFocus(() => policy.WebView.FocusAsync());
                DesktopWebView rejected = await policy.CreateWebViewAsync("focus-ineligible-child", InputOptions("rejected"), new(10, 10, 250, 180), initiallyFocused: true);
                await ReadInputReport(reports.Reader, "rejected:ready");
                await RejectFocus(() => rejected.FocusAsync());
                await CheckForeground(session, activeHandle, "nonfocusable child");
                try { await policy.SetStateAsync(WindowState.Maximized); throw new InvalidOperationException("Nonactivating maximize was silently accepted."); }
                catch (NotSupportedException) { }
                await CheckForeground(session, activeHandle, "nonfocusable maximize");
                if ((await policy.GetSnapshotAsync()).State != WindowState.Normal) throw new InvalidOperationException("Rejected maximize changed window state.");
                await policy.SetStateAsync(WindowState.Fullscreen);
                await CheckForeground(session, activeHandle, "nonfocusable fullscreen");
                await policy.SetStateAsync(WindowState.Normal);
                await policy.SetBoundsAsync(550, 350);
                await CheckForeground(session, activeHandle, "nonfocusable restore and resize");
                nint previousKeyboardFocus = await session.Dispatcher.InvokeAsync(NativeMethods.GetFocus);
                await session.Dispatcher.InvokeAsync(() => { NativeDragFixture.Click(policyHandle, 40, 15); return true; });
                await ReadInputReport(reports.Reader, "policy-pointer-received");
                await CheckForeground(session, activeHandle, "composition focus policy");
                if (await session.Dispatcher.InvokeAsync(NativeMethods.GetFocus) != previousKeyboardFocus)
                    throw new InvalidOperationException("Composition input moved native keyboard focus despite its policy.");
                await policy.WebView.EvaluateAsync(FocusReport("pointer-policy"));
                await ReadRendererFocus(reports.Reader, "pointer-policy");
                if ((await policy.GetSnapshotAsync()).Focused) throw new InvalidOperationException("Renderer logical focus activated the native window.");
                await session.Dispatcher.InvokeAsync(() => { NativeDragFixture.TypeOwnedKey(activeHandle, previousKeyboardFocus, 'Q'); return true; });
                await ReadInputReport(reports.Reader, "sentinel-key:Q");
                await policy.WebView.EvaluateAsync("void(async()=>{const {connectDesktopClient,defineEndpoint}=await import('/netwiv-desktop.js');"
                    + "await (await connectDesktopClient()).invoke(defineEndpoint('input-report'),'policy-key:'+document.querySelector('#first').value+':'+window.policyKeyCount);})();");
                await ReadInputReport(reports.Reader, "policy-key::0");
                await CheckForeground(session, activeHandle, "actual keyboard routing");
                if (await session.Dispatcher.InvokeAsync(NativeMethods.GetFocus) != previousKeyboardFocus)
                    throw new InvalidOperationException("Actual keyboard input changed the owned focus target.");
                await NativeDragFixture.OnSourceThread(() => NativeDragFixture.RequestAutomationFocus(policyHandle));
                await CheckForeground(session, activeHandle, "UIA focus policy");
                await policy.WebView.EvaluateAsync(FocusReport("automation-policy"));
                await ReadRendererFocus(reports.Reader, "automation-policy");
                if (await session.Dispatcher.InvokeAsync(NativeMethods.GetFocus) != previousKeyboardFocus)
                    throw new InvalidOperationException("UI Automation changed the owned keyboard focus target.");

                await policy.SetFocusableAsync(true);
                await CheckForeground(session, activeHandle, "enabling focusability");
                uint enabledStyle = await session.Dispatcher.InvokeAsync(() => unchecked((uint)NativeMethods.GetWindowLongPtr(policyHandle, -20)));
                if ((originalStyle ^ enabledStyle) != 0x08000000 || !(await policy.GetSnapshotAsync()).Enabled)
                    throw new InvalidOperationException("Focusability changed unrelated window styles or Enabled.");
                await policy.SetFocusableAsync(false);
                await selected.ReparentAsync(policy, new(280, 10, 250, 180));
                await RejectFocus(() => selected.FocusAsync());
                await CheckForeground(session, activeHandle, "reparent focus ownership");
                await selected.EvaluateAsync(FocusReport("reparent-policy"));
                await ReadRendererFocus(reports.Reader, "reparent-policy");
                await policy.SetFocusableAsync(true);
                await ActivateFocusWindow(policy, "eligible policy window");
                await selected.FocusAsync(WebViewFocusDirection.Next);
                await selected.EvaluateAsync(InputReportScript("selected"));
                await ReadInputReport(reports.Reader, "selected:first:true");
                await policy.SetStateAsync(WindowState.Maximized);
                await policy.SetStateAsync(WindowState.Fullscreen);
                await policy.SetFocusableAsync(false);
                if ((await policy.GetSnapshotAsync()).Focusable != false || !(await policy.GetSnapshotAsync()).Enabled)
                    throw new InvalidOperationException("Changing focused-window policy disabled input.");
                await selected.EvaluateAsync("void(async()=>{const {connectDesktopClient,defineEndpoint}=await import('/netwiv-desktop.js');"
                    + "const c=await connectDesktopClient(),i=document.querySelector('#first');i.value='';"
                    + "i.addEventListener('input',()=>c.invoke(defineEndpoint('input-report'),'retained-key:'+i.value),{once:true});"
                    + "await c.invoke(defineEndpoint('input-report'),'retained-input-ready');})();");
                await ReadInputReport(reports.Reader, "retained-input-ready");
                nint retainedFocus = await session.Dispatcher.InvokeAsync(NativeMethods.GetFocus);
                await session.Dispatcher.InvokeAsync(() => { NativeDragFixture.TypeOwnedKey(policyHandle, retainedFocus, 'R'); return true; });
                await ReadInputReport(reports.Reader, "retained-key:R");
                await CheckForeground(session, policyHandle, "focused input retained after policy change");
                if (await session.Dispatcher.InvokeAsync(NativeMethods.GetFocus) != retainedFocus)
                    throw new InvalidOperationException("Changing focused-window policy moved the existing keyboard target.");
                await ActivateFocusWindow(active, "sentinel restore");
                await session.Dispatcher.InvokeAsync(() => { NativeDragFixture.CheckOwnedPopupFocus(policyHandle); return true; });
                await ActivateFocusWindow(active, "sentinel after owned popup");
                await policy.SetStateAsync(WindowState.Normal);
                await CheckForeground(session, activeHandle, "normal restore after maximized fullscreen");
                if ((await policy.GetSnapshotAsync()).State != WindowState.Normal) throw new InvalidOperationException("Normal restore required an activating intermediate maximize.");
                await policy.SetVisibleAsync(false);
                await policy.SetVisibleAsync(true);
                await CheckForeground(session, activeHandle, "nonfocusable visibility");
                await policy.CloseAsync();
                await active.CloseAsync();
                if (await session.Dispatcher.InvokeAsync(() => backend.OwnedWindowCount) != 0)
                    throw new InvalidOperationException("Focus-policy windows outlived native close.");
            }
            finally { await session.StopAsync(); }
        }
    }

    private static string FocusReport(string name) => "void(async()=>{const {connectDesktopClient,defineEndpoint}=await import('/netwiv-desktop.js');"
        + "await (await connectDesktopClient()).invoke(defineEndpoint('input-report'),'" + name + ":focus:'+document.hasFocus());})();";

    private static string FocusInputSetup(bool policy) => "void(async()=>{const {connectDesktopClient,defineEndpoint}=await import('/netwiv-desktop.js');"
        + "const c=await connectDesktopClient(),r=value=>c.invoke(defineEndpoint('input-report'),value),input=document.querySelector('#first');"
        + (policy ? "window.policyKeyCount=0;input.addEventListener('input',()=>window.policyKeyCount++);document.addEventListener('mousedown',()=>r('policy-pointer-received'),{once:true});await r('policy-input-ready');"
            : "input.addEventListener('input',()=>r('sentinel-key:'+input.value),{once:true});await r('sentinel-input-ready');") + "})();";

    private static async Task ReadRendererFocus(ChannelReader<string> reports, string name)
    {
        string actual = await reports.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));
        if (actual != name + ":focus:true" && actual != name + ":focus:false")
            throw new InvalidOperationException("Unexpected renderer focus observation: " + actual);
        // Keep the engine observation visible; the separate OS/routing assertions must
        // pass even when WebView2 reports logical focus in the nonfocusable window.
        Console.WriteLine("Focus policy renderer observation: " + actual);
    }

    private static async Task RejectFocus(Func<ValueTask> action)
    {
        try { await action(); }
        catch (InvalidOperationException) { return; }
        throw new InvalidOperationException("An ineligible focus request was accepted.");
    }

    private static async Task ActivateFocusWindow(DesktopWindow window, string stage)
    {
        try { await window.FocusAsync(); }
        catch (Exception error) { throw new InvalidOperationException("Focus acquisition failed at " + stage + ".", error); }
    }

    private static async Task CheckForeground(DesktopSession session, nint expected, string stage)
    {
        nint foreground = await session.Dispatcher.InvokeAsync(NativeMethods.GetForegroundWindow);
        if (foreground != expected)
        {
            string target = session.Windows.FirstOrDefault(window => ((INativeWindowHandle)window.Host).Handle == foreground)?.Id
                ?? "outside the fixture's owned windows";
            throw new InvalidOperationException("Owned foreground changed during " + stage + "; target=" + target + ".");
        }
    }

    private static void RunUnsupportedFocusPolicyScenario()
    {
        var backend = new FocusPolicyUnsupportedBackend();
        using var app = DesktopApplication.CreateBuilder(backend).Build();
        app.Run(async session =>
        {
            try
            {
                foreach (var options in new[] { new WindowOptions { InitiallyFocused = false }, new WindowOptions { Focusable = false } })
                {
                    try { await session.CreateWindowAsync(options); throw new InvalidOperationException("Unsupported creation policy was accepted."); }
                    catch (NotSupportedException) { }
                }
                if (backend.Creations != 0) throw new InvalidOperationException("Unsupported policy reached native creation.");
            }
            finally { await session.StopAsync(); }
        });
    }

    private sealed class FocusPolicyUnsupportedBackend : IDesktopBackend
    {
        private readonly WindowsDesktopBackend inner = new();
        internal int Creations;
        public void Run(DesktopBackendContext context) => inner.Run(context);
        public void RequestStop() => inner.RequestStop();
        public ValueTask<IWindowHost> CreateWindowAsync(WindowOptions window, WebViewOptions view, WebViewCallbacks callbacks, CancellationToken token = default)
        { Creations++; return inner.CreateWindowAsync(window, view, callbacks, token); }
    }
}
