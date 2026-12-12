using NetWiv.Desktop.Services;

namespace NetWiv.Desktop.Bindings;

public sealed partial class DesktopGuestBindings
{
    private void RegisterDialogs(EndpointRegistry endpoints)
    {
        endpoints.Add(Prefix + "dialog.message", json.GuestMessageDialogRequest, json.MessageDialogResult, (r, c, token) =>
        {
            ArgumentNullException.ThrowIfNull(r.Options);
            Defined(r.Options.Buttons); Defined(r.Options.Icon);
            ValidateText(r.Options.Title, 4096); ValidateText(r.Options.Message, 64 * 1024);
            return DialogService(c, r.WindowId, token, (service, parent) => service.SupportedCapabilities.MessageDialogs
                ? service.ShowMessageDialogAsync(r.Options, parent, token)
                : throw new NotSupportedException("Message dialogs are unavailable."));
        });
        endpoints.Add(Prefix + "dialog.file", json.GuestFileDialogRequest, json.FileDialogResult, (r, c, token) =>
        {
            ArgumentNullException.ThrowIfNull(r.Options);
            Defined(r.Options.Kind);
            return DialogService(c, r.WindowId, token, (service, parent) => service.SupportedCapabilities.FileDialogs
                ? service.ShowFileDialogAsync(r.Options, parent, token)
                : throw new NotSupportedException("File dialogs are unavailable."));
        });
    }

    private ValueTask<T> DialogService<T>(EndpointContext context, string? windowId, CancellationToken token,
        Func<IDesktopServices, INativeWindowHandle, ValueTask<T>> operation) => Session.InvokeForDocumentAsync(context, async _ =>
    {
        var parent = Target(context, windowId).Host as INativeWindowHandle
            ?? throw new NotSupportedException("The window does not expose a native dialog parent.");
        var service = CreateServices();
        try { return await operation(service, parent).ConfigureAwait(false); }
        finally
        {
            await ReleaseServiceAsync(service).ConfigureAwait(false);
        }
    }, token);
}
