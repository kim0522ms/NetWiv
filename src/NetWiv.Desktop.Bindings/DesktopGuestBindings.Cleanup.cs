using NetWiv.Desktop.Services;

namespace NetWiv.Desktop.Bindings;

public sealed partial class DesktopGuestBindings
{
    private readonly object cleanupGate = new();
    private readonly Dictionary<IDesktopServices, ServiceOwner> serviceOwners = new(ReferenceEqualityComparer.Instance);
    private readonly List<Exception> cleanupFailures = [];
    private bool stoppingServices;
    private int serviceReservations;
    private IDesktopServices? clipboardWriter;
    private IDesktopServices? notificationService;

    private sealed class ServiceOwner(IDesktopServices service)
    {
        public IDesktopServices Service { get; } = service;
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Started;
    }
    private interface IGuestResourceCleanup { Task Cleanup { get; } }

    private IDesktopServices CreateServices()
    {
        lock (cleanupGate)
        {
            if (stoppingServices || cleanupFailures.Count != 0) throw new InvalidOperationException("Native service admission is closed.");
            if (serviceOwners.Count + serviceReservations >= 128) throw new InvalidOperationException("The native service ownership limit was reached.");
            serviceReservations++;
        }
        try
        {
            var service = options.CreateServices?.Invoke(Session.Dispatcher)
                ?? throw new NotSupportedException("Native desktop services were not configured.");
            lock (cleanupGate) serviceOwners.Add(service, new(service));
            return service;
        }
        finally { lock (cleanupGate) serviceReservations--; }
    }

    // Called on the system/UI turn. Native disposal starts while the pump is still running.
    private Task ReleaseService(IDesktopServices service)
    {
        ServiceOwner owner;
        lock (cleanupGate)
        {
            if (!serviceOwners.TryGetValue(service, out owner!)) return Task.CompletedTask;
            if (owner.Started) return owner.Completion.Task;
            owner.Started = true;
        }
        try
        {
            using var scope = UiExecutionContext.System();
            var operation = service.DisposeAsync();
            if (operation.IsCompletedSuccessfully) { operation.GetAwaiter().GetResult(); FinishService(owner, null); }
            else _ = ObserveServiceCleanup(owner, operation);
        }
        catch (Exception error) { FinishService(owner, error); }
        return owner.Completion.Task;
    }
    private async Task ObserveServiceCleanup(ServiceOwner owner, ValueTask operation)
    {
        Exception? failure = null;
        try { await operation.ConfigureAwait(false); }
        catch (Exception error) { failure = error; }
        FinishService(owner, failure);
    }
    private void FinishService(ServiceOwner owner, Exception? failure)
    {
        lock (cleanupGate)
        {
            serviceOwners.Remove(owner.Service);
            if (failure is not null) cleanupFailures.Add(failure);
        }
        if (failure is null) owner.Completion.TrySetResult();
        else
        {
            owner.Completion.TrySetException(failure);
            // Revocation has no awaiting guest. Stop retains and reports the failure.
            _ = owner.Completion.Task.Exception;
        }
    }
    private async ValueTask ReleaseServiceAsync(IDesktopServices service)
    {
        var completion = await Session.Dispatcher.InvokeSystemAsync(() => ReleaseService(service)).ConfigureAwait(false);
        await completion.ConfigureAwait(false);
    }
    private void RecordCleanupFailure(Exception failure)
    { lock (cleanupGate) cleanupFailures.Add(failure); }
    private static async Task AwaitCleanup(Task pending, Exception? synchronousFailure = null)
    {
        Exception? asynchronousFailure = null;
        try { await pending.ConfigureAwait(false); }
        catch (Exception error) { asynchronousFailure = error; }
        if (synchronousFailure is not null && asynchronousFailure is not null)
            throw new AggregateException("Native detach and asynchronous cleanup failed.", synchronousFailure, asynchronousFailure);
        if (synchronousFailure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(synchronousFailure).Throw();
        if (asynchronousFailure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(asynchronousFailure).Throw();
    }

    private ValueTask<bool> ClipboardWriteOperation(EndpointContext context, CancellationToken token,
        Func<DesktopServiceCapabilities, bool> supported, Func<IDesktopServices, ValueTask> operation) =>
        Session.InvokeForDocumentAsync(context, async _ =>
        {
            var service = clipboardWriter ?? CreateServices();
            var retained = ReferenceEquals(clipboardWriter, service);
            try
            {
                if (!supported(service.SupportedCapabilities)) throw new NotSupportedException("This clipboard operation is unavailable.");
                clipboardWriter ??= service;
                retained = true;
                await operation(service).ConfigureAwait(false);
                return true;
            }
            finally { if (!retained) await ReleaseServiceAsync(service).ConfigureAwait(false); }
        }, token);

    private async ValueTask DrainServiceCleanup()
    {
        var pending = await Session.Dispatcher.InvokeSystemAsync(() =>
        {
            IDesktopServices[] remaining;
            lock (cleanupGate) { stoppingServices = true; remaining = serviceOwners.Keys.ToArray(); }
            clipboardWriter = null;
            notificationService = null;
            return remaining.Select(ReleaseService).ToArray();
        }).ConfigureAwait(false);
        try { await Task.WhenAll(pending).ConfigureAwait(false); }
        catch { /* Every native failure is retained below, including already removed owners. */ }
        Exception[] failures;
        lock (cleanupGate) { failures = cleanupFailures.ToArray(); cleanupFailures.Clear(); }
        if (failures.Length != 0) throw new AggregateException("Guest native cleanup failed.", failures);
    }
}
