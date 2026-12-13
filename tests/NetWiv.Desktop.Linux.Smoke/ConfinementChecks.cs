using System.Runtime.ExceptionServices;
using NetWiv.Desktop;
using NetWiv.Desktop.Linux;

internal static class ConfinementChecks
{
    private static readonly WebViewOptions Page = new()
    {
        ResourceHandler = (_, _) => ValueTask.FromResult(new ResourceResponse(200, "text/html",
            "<!doctype html><body>Confinement test"u8.ToArray()))
    };

    internal static void Run(bool input)
    {
        var backend = new LinuxDesktopBackend();
        using var application = DesktopApplication.CreateBuilder(backend).Build();
        Exception? failure = null;
        application.Run(async session =>
        {
            try { await Check(session, backend, input); }
            catch (Exception error) { failure = error; }
            finally { await session.StopAsync(); }
        });
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
        if (!backend.IsNativeStateReleased || LinuxWindow.CallbackRootCount != 0)
            throw new InvalidOperationException("Cursor confinement retained native owners.");
    }

    private static async Task Check(DesktopSession session, LinuxDesktopBackend backend, bool input)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = timeout.Token;
        var ordinary = await session.CreateWindowAsync(new() { Id = "ordinary", State = input ? WindowState.Fullscreen : WindowState.Normal }, Page);
        await Ready(ordinary.WebView, token);
        if ((await ordinary.GetInteractionCapabilitiesAsync()).HasFlag(WindowInteractionCapabilities.CursorConfinementRequest))
            throw new InvalidOperationException("A default window advertised asynchronous confinement.");
        await Reject<NotSupportedException>(async () => await ordinary.RequestCursorConfinementAsync());
        var options = new WindowOptions { Id = "reserved", EnableCursorConfinement = true, State = WindowState.Fullscreen };
        if (!backend.SupportsCursorConfinement)
        {
            if (input) throw new InvalidOperationException("Use an isolated Wayland compositor with pointer constraints.");
            await Reject<NotSupportedException>(async () => await session.CreateWindowAsync(options, Page));
            Console.WriteLine("PASS unsupported compositor and default policy reject confinement");
            return;
        }
        var window = await session.CreateWindowAsync(options, Page);
        await Ready(window.WebView, token);
        if (!(await window.GetInteractionCapabilitiesAsync()).HasFlag(WindowInteractionCapabilities.CursorConfinementRequest))
        {
            if (input) throw new InvalidOperationException("The reserved window omitted its confinement capability.");
            await Reject<NotSupportedException>(async () => await window.RequestCursorConfinementAsync());
            Console.WriteLine("PASS Wayland seat without pointer omits and rejects cursor confinement");
            return;
        }
        var bounds = new LogicalRect(0, 0, 90, 50);
        var child = await ordinary.CreateWebViewAsync("child", Page, bounds);
        await Ready(child, token);
        await Reject<NotSupportedException>(async () => await child.ReparentAsync(window, bounds));
        if (child.Parent != ordinary || child.IsClosed) throw new InvalidOperationException("Cross-policy reparent changed ownership.");
        await child.CloseAsync();
        await ordinary.SetVisibleAsync(false);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Reject<OperationCanceledException>(async () => await window.RequestCursorConfinementAsync(cancelled.Token));

        await session.Dispatcher.InvokeAsync(() =>
        {
            var host = (ICursorConfinementHost)window.Host;
            var request = host.RequestCursorConfinement(default);
            if (request.State != CursorConfinementState.Pending || request.Activation.IsCompleted)
                throw new InvalidOperationException("Issuing a native request was mistaken for activation.");
            if (!request.DisposeAsync().IsCompletedSuccessfully || !request.Activation.IsCompletedSuccessfully || request.Activation.Result)
                throw new InvalidOperationException("Withdrawing before compositor acknowledgement reported activation.");
            return true;
        });
        using var lifetime = new CancellationTokenSource();
        await using var pending = await window.RequestCursorConfinementAsync(lifetime.Token);
        await Reject<InvalidOperationException>(async () => await window.RequestCursorConfinementAsync());
        lifetime.Cancel();
        await pending.Completion.WaitAsync(token);
        if (pending.State != CursorConfinementState.Released || !pending.Activation.IsCompleted)
            throw new InvalidOperationException("Cancellation did not finish the request.");
        var disposed = await window.RequestCursorConfinementAsync();
        await Task.WhenAll(disposed.DisposeAsync().AsTask(), disposed.DisposeAsync().AsTask()).WaitAsync(token);
        await using var hide = await window.RequestCursorConfinementAsync();
        await window.SetVisibleAsync(false);
        await hide.Completion.WaitAsync(token);
        await Reject<InvalidOperationException>(async () => await window.RequestCursorConfinementAsync());
        await window.SetVisibleAsync(true);
        if (input)
        {
            await InstallLockProbe(window);
            using var release = new CancellationTokenSource();
            await using var active = await window.RequestCursorConfinementAsync(release.Token);
            Console.WriteLine("INPUT click reserved window");
            if (!await active.Activation.WaitAsync(token) || active.State != CursorConfinementState.Active)
                throw new InvalidOperationException("The compositor did not activate confinement.");
            while (await Eval(window, "globalThis.result") == "waiting") await Task.Delay(30, token);
            if (await Eval(window, "globalThis.result") != "denied")
                throw new InvalidOperationException("The reserved WebView accepted a conflicting pointer lock.");
            release.Cancel();
            await active.Completion.WaitAsync(token);
            if (active.State != CursorConfinementState.Released || !active.Activation.Result)
                throw new InvalidOperationException("Releasing an active request lost the activation result.");
            Console.WriteLine("PASS native Wayland confinement active and competing JavaScript lock denied");
        }
        await using var closing = await window.RequestCursorConfinementAsync();
        await window.CloseAsync();
        await closing.Completion.WaitAsync(token);
        if (closing.State != CursorConfinementState.Released) throw new InvalidOperationException("Closing retained confinement.");
        if (input)
        {
            await ordinary.SetVisibleAsync(true);
            await InstallLockProbe(ordinary);
            Console.WriteLine("INPUT click ordinary window");
            while (await Eval(ordinary, "globalThis.result") == "waiting") await Task.Delay(30, token);
            if (await Eval(ordinary, "globalThis.result") != "locked")
                throw new InvalidOperationException("The ordinary WebView lost its pointer lock behavior.");
            await Eval(ordinary, "document.exitPointerLock();true");
            while (await Eval(ordinary, "globalThis.result") != "free") await Task.Delay(30, token);
            Console.WriteLine("PASS default WebView pointer lock and unlock");
        }
        Console.WriteLine("PASS opt-in, policy boundary, duplicate rejection, cancellation, disposal, unmap and closure");
    }

    private static Task<string> InstallLockProbe(DesktopWindow window) => Eval(window, """
        globalThis.result = 'waiting';
        document.addEventListener('pointerlockerror', () => result = 'denied');
        document.addEventListener('pointerlockchange', () => result = document.pointerLockElement ? 'locked' : 'free');
        document.addEventListener('click', () => document.body.requestPointerLock(), { once: true });
        true
        """);

    private static async Task<string> Eval(DesktopWindow window, string script) =>
        await await window.Dispatcher.InvokeAsync(() => ((LinuxWindow)window.Host).EvaluateOnUi(script));

    private static async Task Ready(DesktopWebView view, CancellationToken token)
    {
        while ((await view.GetSnapshotAsync()).Loading) await Task.Delay(20, token);
    }

    private static async Task Reject<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }
}
