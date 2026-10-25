using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NetWiv.Desktop.Services;

public sealed partial class MacDesktopServices
{
    public async ValueTask<FileDialogResult> ShowFileDialogAsync(FileDialogOptions options,
        INativeWindowHandle? parent = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!Enum.IsDefined(options.Kind)) throw new ArgumentOutOfRangeException(nameof(options));
        var extensions = FlattenExtensions(options.Filters);
        foreach (var text in new[] { options.Title, options.InitialDirectory, options.SuggestedFileName })
            if (text is not null) ValidateText(text, nameof(options));
        var operation = await dispatcher.InvokeAsync(() =>
        {
            VerifyAccess();
            var pending = AddOperation(true, cancellationToken);
            pending.Dialog = MacServiceNative.FileDialog(sink, pending.Id, ParentHandle(parent), (int)options.Kind,
                options.Title ?? "", options.InitialDirectory ?? "", options.SuggestedFileName ?? "", extensions);
            if (pending.Dialog == 0)
            {
                CompleteFailure(pending, new InvalidOperationException("AppKit file dialog creation failed."));
                return pending;
            }
            RegisterCancellation(pending);
            return pending;
        }, cancellationToken).ConfigureAwait(false);
        return await operation.Files.Task.ConfigureAwait(false);
    }

    public async ValueTask<MessageDialogResult> ShowMessageDialogAsync(MessageDialogOptions options,
        INativeWindowHandle? parent = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ValidateText(options.Title, nameof(options)); ValidateText(options.Message, nameof(options));
        if (!Enum.IsDefined(options.Buttons) || !Enum.IsDefined(options.Icon)) throw new ArgumentOutOfRangeException(nameof(options));
        options.ValidateLabels();
        var operation = await dispatcher.InvokeAsync(() =>
        {
            VerifyAccess();
            var pending = AddOperation(false, cancellationToken);
            pending.Dialog = MacServiceNative.MessageDialog(sink, pending.Id, ParentHandle(parent), options.Title,
                options.Message, (int)options.Buttons, (int)options.Icon, options.OkLabel ?? "OK",
                options.CancelLabel ?? "Cancel", options.YesLabel ?? "Yes", options.NoLabel ?? "No");
            if (pending.Dialog == 0)
            {
                CompleteFailure(pending, new InvalidOperationException("AppKit message dialog creation failed."));
                return pending;
            }
            RegisterCancellation(pending);
            return pending;
        }, cancellationToken).ConfigureAwait(false);
        return (MessageDialogResult)await operation.Value.Task.ConfigureAwait(false);
    }

    /// <summary>Explicitly asks the application bundle's notification authorization. Denial returns false.</summary>
    public async ValueTask<bool> RequestNotificationPermissionAsync(CancellationToken beforeAdmission = default)
    {
        var operation = await dispatcher.InvokeAsync(() =>
        {
            VerifyAccess();
            var pending = AddOperation(false, default);
            if (MacServiceNative.NotificationPermission(sink, pending.Id) == 0)
                CompleteFailure(pending, new InvalidOperationException("Notification authorization requires a valid application bundle."));
            return pending;
        }, beforeAdmission).ConfigureAwait(false);
        return await operation.Value.Task.ConfigureAwait(false) == 1;
    }

    public async ValueTask<NotificationReceipt> SendNotificationAsync(NotificationOptions notification,
        CancellationToken beforeAdmission = default)
    {
        ArgumentNullException.ThrowIfNull(notification);
        notification.Validate();
        if (notification.Icon is not null || notification.IconName is not null)
            throw new PlatformNotSupportedException("Custom notification icons are supported only by the Linux adapter.");
        ValidateApplicationId(notification.ApplicationId);
        ValidateText(notification.Title, nameof(notification)); ValidateText(notification.Body, nameof(notification));
        var identifier = Guid.NewGuid().ToString("N");
        var operation = await dispatcher.InvokeAsync(() =>
        {
            VerifyAccess();
            var pending = AddOperation(false, default);
            var submitted = MacServiceNative.NotificationSubmit(sink, pending.Id, notification.ApplicationId, identifier,
                notification.Title, notification.Body, (int)notification.Sound, notification.SoundName ?? "", (int)notification.ForegroundPresentation);
            if (submitted != 1)
                CompleteFailure(pending, submitted == -1
                    ? new NotSupportedException("The named notification sound must be a supported short audio asset in this application bundle.")
                    : new InvalidOperationException(submitted == -2 ? "Another owner controls the notification center delegate."
                        : "Notification identity or configuration does not match the running application bundle."));
            return pending;
        }, beforeAdmission).ConfigureAwait(false);
        await operation.Value.Task.ConfigureAwait(false);
        return new NotificationReceipt(identifier);
    }

    internal static string FlattenExtensions(IReadOnlyList<FileDialogFilter> filters)
    {
        ArgumentNullException.ThrowIfNull(filters);
        var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var filter in filters)
        {
            ArgumentNullException.ThrowIfNull(filter); ValidateText(filter.Name, nameof(filters));
            foreach (var raw in filter.Extensions)
            {
                ArgumentNullException.ThrowIfNull(raw);
                if (raw == "*") return "";
                var extension = raw.TrimStart('.');
                if (extension.Length == 0 || extension.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '.' and not '-' and not '_'))
                    throw new ArgumentException("File dialog extensions must be literal extension names or '*'.", nameof(filters));
                extensions.Add(extension);
            }
        }
        return string.Join('\n', extensions);
    }

    private PendingOperation AddOperation(bool file, CancellationToken token)
    {
        var pending = new PendingOperation(++nextOperation, file, token);
        operations.Add(pending.Id, pending);
        return pending;
    }
    private void RegisterCancellation(PendingOperation pending)
    {
        pending.Registration = pending.Token.Register(() =>
        {
            try
            {
                dispatcher.PostSystem(() =>
                {
                    if (!operations.TryGetValue(pending.Id, out var current) || !ReferenceEquals(current, pending)) return;
                    pending.CancellationRequested = true;
                    MacServiceNative.DialogCancel(pending.Dialog);
                });
            }
            catch (InvalidOperationException error)
            {
                pending.Fault(error);
                try
                {
                    QueueEmergencyCleanup(() =>
                    {
                        if (operations.TryGetValue(pending.Id, out var current) && ReferenceEquals(current, pending) && pending.Dialog != 0)
                            MacServiceNative.DialogCancel(pending.Dialog);
                    });
                }
                catch (ObjectDisposedException) { /* Final cleanup already retired this owner. */ }
            }
        });
    }
    private bool TakeOperation(PendingOperation pending)
    {
        if (!operations.Remove(pending.Id)) return false;
        pending.Registration.Dispose();
        if (pending.Dialog != 0) { MacServiceNative.DialogRelease(pending.Dialog); pending.Dialog = 0; }
        return true;
    }
    private void CompleteFailure(PendingOperation pending, Exception error)
    {
        if (!TakeOperation(pending)) return;
        pending.Fault(error);
        pending.Finished.TrySetResult();
    }
    private bool CompleteCancellation(PendingOperation pending)
    {
        if (pending.DisposalRequested)
        {
            CompleteFailure(pending, new ObjectDisposedException(nameof(MacDesktopServices)));
            return true;
        }
        if (!pending.CancellationRequested) return false;
        if (!TakeOperation(pending)) return true;
        if (pending.IsFile) pending.Files.TrySetCanceled(pending.Token); else pending.Value.TrySetCanceled(pending.Token);
        pending.Finished.TrySetResult();
        return true;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void NativeCompletion(nint context, ulong identifier, long status)
    {
        using var scope = UiExecutionContext.Suppress();
        var service = (MacDesktopServices)GCHandle.FromIntPtr(context).Target!;
        if (identifier == 0 && status == -3)
        {
            try { service.DrainEmergencyCleanup(); }
            catch (Exception error) { service.callbackError = error; }
            return;
        }
        try
        {
            service.dispatcher.PostSystem(() =>
            {
                if (!service.operations.TryGetValue(identifier, out var pending) || service.CompleteCancellation(pending)) return;
                if (status < 0)
                {
                    service.CompleteFailure(pending, status == -2 ? new UnauthorizedAccessException("Notification authorization is not granted.") :
                        new InvalidOperationException("The AppKit operation failed."));
                    return;
                }
                if (!service.TakeOperation(pending)) return;
                pending.Value.TrySetResult(status); pending.Finished.TrySetResult();
            });
        }
        catch (Exception error)
        {
            // All native completion callbacks are delivered on AppKit's main
            // thread. The OS operation is already terminal: finish its managed
            // owner directly if the bounded dispatcher rejects the completion.
            if (service.operations.TryGetValue(identifier, out var pending)) service.CompleteFailure(pending, error);
            else service.callbackError = error;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void NativeFiles(nint context, ulong identifier, int status, nuint count, nint paths)
    {
        using var scope = UiExecutionContext.Suppress();
        var service = (MacDesktopServices)GCHandle.FromIntPtr(context).Target!;
        try
        {
            if (count > int.MaxValue || status < 0 && count != 0) throw new InvalidDataException("Invalid AppKit dialog completion.");
            var copied = new string[(int)count];
            for (var index = 0; index < copied.Length; index++)
                copied[index] = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(paths, checked(index * IntPtr.Size)))
                    ?? throw new InvalidDataException("AppKit returned an invalid file path.");
            service.dispatcher.PostSystem(() =>
            {
                if (!service.operations.TryGetValue(identifier, out var pending) || service.CompleteCancellation(pending)) return;
                if (status < 0) { service.CompleteFailure(pending, new InvalidOperationException("The AppKit file dialog failed.")); return; }
                if (!service.TakeOperation(pending)) return;
                pending.Files.TrySetResult(new FileDialogResult(status == 1 ? DialogOutcome.Accepted : DialogOutcome.CancelledByUser, copied));
                pending.Finished.TrySetResult();
            });
        }
        catch (Exception error)
        {
            if (service.operations.TryGetValue(identifier, out var pending)) service.CompleteFailure(pending, error);
            else service.callbackError = error;
        }
    }

    private sealed class PendingOperation(ulong id, bool file, CancellationToken token)
    {
        internal ulong Id { get; } = id;
        internal bool IsFile { get; } = file;
        internal CancellationToken Token { get; } = token;
        internal nint Dialog;
        internal bool CancellationRequested;
        internal bool DisposalRequested;
        internal CancellationTokenRegistration Registration;
        internal TaskCompletionSource<long> Value { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<FileDialogResult> Files { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void Fault(Exception error)
        {
            if (IsFile) Files.TrySetException(error); else Value.TrySetException(error);
        }
    }
}
