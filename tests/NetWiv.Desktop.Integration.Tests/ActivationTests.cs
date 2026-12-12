using System.Diagnostics;
using NetWiv.Desktop;
using NetWiv.Desktop.Integration;

internal static class ActivationTests
{
    internal static async Task Run(string root)
    {
        await Delivery(root);
        await SequentialDelivery(root);
        await StopDuringStartup(root);
        await SubscriberFailure(root);
    }

    private static async Task Delivery(string root)
    {
        var identity = new DesktopAppIdentity("org.netwiv.activation" + Guid.NewGuid().ToString("N"), "Activation fixture", Environment.ProcessPath!);
        var state = Path.Combine(root, "activation-state");
        var primary = (await SingleInstanceSession.StartOrForwardAsync(identity, new([], root), state)).Primary!;
        var initialArguments = new[] { "netwiv-activation://initial" };
        await using var activation = new SingleInstanceActivation(primary,
            new(["netwiv-activation"], [new(".nvtest", "application/x-netwiv-test")]), new(initialArguments, root));
        initialArguments[0] = "netwiv-activation://mutated";
        using var backend = new ActivationBackend();
        var builder = DesktopApplication.CreateBuilder(backend);
        builder.ExitOnLastWindowClose = false;
        builder.Lifecycles.Add(activation);
        using var application = builder.Build();
        var starting = Signal(); var releaseStartup = Signal(); var complete = Signal();
        List<string> observed = []; var rejected = 0; var uiThread = 0;
        activation.Rejected += (_, _) =>
        {
            Check(Environment.CurrentManagedThreadId == uiThread, "Rejected launch left the UI thread.");
            rejected++;
        };
        var run = Task.Run(() => application.Run(async session =>
        {
            uiThread = backend.UiThread;
            session.Reopened += () =>
            {
                Check(Environment.CurrentManagedThreadId == uiThread, "Reopen left the UI thread.");
                observed.Add("reopen"); complete.TrySetResult(); session.RequestStop();
            };
            session.OpenedUrls += urls =>
            {
                Check(Environment.CurrentManagedThreadId == uiThread, "URL batch left the UI thread.");
                observed.Add(string.Join('|', urls.Select(uri => uri.AbsoluteUri)));
            };
            starting.TrySetResult();
            await releaseStartup.Task;
        }));
        await starting.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var file = Path.Combine(root, "ordered file.nvtest");
        Check((await SingleInstanceSession.StartOrForwardAsync(identity,
            new(["netwiv-activation://first", "ordered file.nvtest", "netwiv-activation://third"], root), state)).Forwarded,
            "Secondary batch did not forward.");
        Check((await SingleInstanceSession.StartOrForwardAsync(identity,
            new(["netwiv-activation://valid", "https://undeclared.invalid"], root), state)).Forwarded, "Rejected target did not reach transport.");
        Check((await SingleInstanceSession.StartOrForwardAsync(identity, new([], root), state)).Forwarded, "Reopen did not forward.");
        Check(observed.Count == 0 && rejected == 0, "Activation ran before application startup completed.");
        releaseStartup.TrySetResult();
        await complete.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Check(rejected == 1 && observed.SequenceEqual(new[]
        {
            new Uri("netwiv-activation://initial").AbsoluteUri,
            string.Join('|', new Uri("netwiv-activation://first").AbsoluteUri, new Uri(file).AbsoluteUri,
                new Uri("netwiv-activation://third").AbsoluteUri), "reopen"
        }), "Initial, ordered or atomic rejection delivery failed.");
        var replacement = await SingleInstanceSession.StartOrForwardAsync(identity, new([], root), state);
        Check(replacement.Primary is not null, "Activation lifecycle retained the presence lock.");
        await replacement.Primary!.DisposeAsync();
    }

    private static async Task SequentialDelivery(string root)
    {
        var identity = new DesktopAppIdentity("org.netwiv.activationbounds" + Guid.NewGuid().ToString("N"), "Activation fixture", Environment.ProcessPath!);
        var state = Path.Combine(root, "activation-bounds-state");
        var primary = (await SingleInstanceSession.StartOrForwardAsync(identity, new([], root), state)).Primary!;
        await using var activation = new SingleInstanceActivation(primary, new(["netwiv-activation"]), new(["netwiv-activation://initial"], root));
        using var backend = new ActivationBackend();
        var builder = DesktopApplication.CreateBuilder(backend);
        builder.ExitOnLastWindowClose = false; builder.Lifecycles.Add(activation);
        using var application = builder.Build();
        using var releaseDelivery = new ManualResetEventSlim();
        var entered = Signal(); var delivered = 0;
        var run = Task.Run(() => application.Run(session =>
        {
            session.OpenedUrls += _ =>
            {
                if (++delivered == 1)
                {
                    entered.TrySetResult();
                    if (!releaseDelivery.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("Activation delivery was not released.");
                }
                if (delivered == 33) session.RequestStop();
            };
            return ValueTask.CompletedTask;
        }));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            for (var index = 0; index < 32; index++)
                Check((await SingleInstanceSession.StartOrForwardAsync(identity,
                    new(["netwiv-activation://queued/" + index], root), state)).Forwarded, "Bounded launch did not forward.");
            try
            {
                await SingleInstanceSession.StartOrForwardAsync(identity, new(["netwiv-activation://overflow"], root), state);
                throw new Exception("Consumer drained launches while UI delivery was pending.");
            }
            catch (IOException) { }
        }
        finally { releaseDelivery.Set(); }
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Check(delivered == 33, "Queued activation delivery lost or duplicated a batch.");
    }

    private static async Task StopDuringStartup(string root)
    {
        var identity = new DesktopAppIdentity("org.netwiv.cancelactivation" + Guid.NewGuid().ToString("N"), "Activation fixture", Environment.ProcessPath!);
        var state = Path.Combine(root, "activation-cancel-state");
        var primary = (await SingleInstanceSession.StartOrForwardAsync(identity, new([], root), state)).Primary!;
        await using var activation = new SingleInstanceActivation(primary, new(["netwiv-activation"]), new(["netwiv-activation://initial"], root));
        using var backend = new ActivationBackend();
        var builder = DesktopApplication.CreateBuilder(backend);
        builder.ExitOnLastWindowClose = false; builder.Lifecycles.Add(activation);
        using var application = builder.Build();
        await Task.Run(() => application.Run(session =>
        {
            session.OpenedUrls += _ => throw new Exception("Activation ran after startup requested shutdown.");
            // Keep startup pending through shutdown, as in a native restart.
            return session.StopAsync();
        })).WaitAsync(TimeSpan.FromSeconds(10));
        var replacement = await SingleInstanceSession.StartOrForwardAsync(identity, new([], root), state);
        Check(replacement.Primary is not null, "Canceled startup retained the presence lock.");
        await replacement.Primary!.DisposeAsync();
    }

    private static async Task SubscriberFailure(string root)
    {
        var identity = new DesktopAppIdentity("org.netwiv.activationfailure" + Guid.NewGuid().ToString("N"), "Activation fixture", Environment.ProcessPath!);
        var state = Path.Combine(root, "activation-failure-state");
        var primary = (await SingleInstanceSession.StartOrForwardAsync(identity, new([], root), state)).Primary!;
        var activation = new SingleInstanceActivation(primary, new(["netwiv-activation"]), new(["netwiv-activation://initial"], root));
        using var backend = new ActivationBackend();
        var builder = DesktopApplication.CreateBuilder(backend);
        builder.ExitOnLastWindowClose = false; builder.Lifecycles.Add(activation);
        using var application = builder.Build();
        try
        {
            await Task.Run(() => application.Run(session =>
            {
                session.OpenedUrls += _ => throw new InvalidDataException("Synthetic activation subscriber failure.");
                return ValueTask.CompletedTask;
            })).WaitAsync(TimeSpan.FromSeconds(10));
            throw new Exception("A failed subscriber was not reported by the application.");
        }
        catch (InvalidOperationException error) when (error.InnerException is InvalidDataException) { }
        finally
        {
            try { await activation.DisposeAsync(); }
            catch (InvalidDataException) { }
        }
        var replacement = await SingleInstanceSession.StartOrForwardAsync(identity, new([], root), state);
        Check(replacement.Primary is not null, "Failed subscriber teardown retained the presence lock.");
        await replacement.Primary!.DisposeAsync();
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
}

internal sealed class ActivationBackend : IDesktopBackend, IDisposable
{
    private readonly AutoResetEvent signal = new(false);
    private QueuedUiDispatcher? dispatcher;
    private DesktopBackendContext? context;
    private bool stopping, stopped;
    internal int UiThread { get; private set; }

    public void Run(DesktopBackendContext value)
    {
        UiThread = Environment.CurrentManagedThreadId;
        context = value; dispatcher = new(() => signal.Set());
        context.Start(dispatcher, new Uri("netwiv://app/"));
        var timeout = Stopwatch.StartNew();
        while (!stopped && timeout.Elapsed < TimeSpan.FromSeconds(15)) { signal.WaitOne(10); dispatcher.Drain(); }
        if (!stopped) throw new TimeoutException("Activation fixture did not stop.");
        context.Stopped();
    }

    public void RequestStop() => dispatcher!.PostSystem(() => _ = Stop());
    private async Task Stop()
    {
        if (stopping) return;
        stopping = true;
        await context!.PrepareStopAsync();
        await dispatcher!.InvokeSystemAsync(() => { stopped = true; dispatcher!.Stop(); return true; });
    }
    public ValueTask<IWindowHost> CreateWindowAsync(WindowOptions window, WebViewOptions view,
        WebViewCallbacks callbacks, CancellationToken beforeAdmission = default) => throw new NotSupportedException();
    public void Dispose() => signal.Dispose();
}
