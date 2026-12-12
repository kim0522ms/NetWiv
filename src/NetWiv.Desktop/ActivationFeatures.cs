namespace NetWiv.Desktop;

public sealed partial class DesktopSession
{
    private readonly TaskCompletionSource startupReady = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Waits for lifecycle startup and the application's startup delegate to return.
    /// Stopping before readiness cancels the wait. Lifecycle StartAsync must not await this method.</summary>
    public Task WaitForStartupAsync(CancellationToken cancellationToken = default)
    {
        UiExecutionContext.RequireHostContext();
        cancellationToken.ThrowIfCancellationRequested();
        return startupReady.Task.WaitAsync(cancellationToken);
    }

    /// <summary>Delivers a trusted host activation after application startup. An empty batch raises
    /// Reopened; otherwise OpenedUrls receives an immutable ordered snapshot. This grants no file or guest authority.</summary>
    public async ValueTask DispatchActivationAsync(IReadOnlyList<Uri> urls, CancellationToken beforeAdmission = default)
    {
        UiExecutionContext.RequireHostContext();
        var immutable = SnapshotActivationUrls(urls);
        using var scope = UiExecutionContext.Suppress();
        await WaitForStartupAsync(beforeAdmission).ConfigureAwait(false);
        var notifying = false;
        try
        {
            await Dispatcher.InvokeAsync(() =>
            {
                if (State != DesktopSessionState.Running) throw new InvalidOperationException("The desktop session is stopping.");
                using var callbackScope = UiExecutionContext.Suppress();
                notifying = true;
                if (immutable.Count == 0) Reopened?.Invoke();
                else OpenedUrls?.Invoke(immutable);
                return true;
            }, beforeAdmission).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (notifying)
        {
            // Subscriber cancellation is an application failure, not cancellation of queued host admission.
            throw new InvalidOperationException("An activation subscriber canceled delivery.", error);
        }
        catch (InvalidOperationException) when (!notifying && StoppingToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(StoppingToken);
        }
    }

    internal void CompleteStartup()
    {
        lock (gate)
        {
            if (state == DesktopSessionState.Running) startupReady.TrySetResult();
            else startupReady.TrySetCanceled();
        }
    }
    private void CancelStartup() => startupReady.TrySetCanceled();

    internal static IReadOnlyList<Uri> SnapshotActivationUrls(IReadOnlyList<Uri> urls)
    {
        ArgumentNullException.ThrowIfNull(urls);
        if (urls.Count > 128) throw new ArgumentException("An activation may contain at most 128 URLs.", nameof(urls));
        var snapshot = urls.ToArray();
        if (snapshot.Length > 128 || snapshot.Any(uri => uri is null || !uri.IsAbsoluteUri)
            || snapshot.Sum(uri => (long)uri.AbsoluteUri.Length) > 1024 * 1024)
            throw new ArgumentException("Activation URLs must be absolute and bounded to one MiB of text.", nameof(urls));
        return Array.AsReadOnly(snapshot);
    }
}
