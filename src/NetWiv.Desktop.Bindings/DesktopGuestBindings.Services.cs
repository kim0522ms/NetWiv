using System.Runtime.CompilerServices;
using System.Text;
using NetWiv.Desktop.Services;

namespace NetWiv.Desktop.Bindings;

public sealed partial class DesktopGuestBindings
{
    private void RegisterServices(EndpointRegistry endpoints)
    {
        endpoints.Add(Prefix + "clipboard.clear", json.EmptyRequest, json.Boolean, (r, c, token) =>
            ClipboardWriteOperation(c, token, capabilities => capabilities.ClipboardClear, service => service.ClearClipboardAsync(token)));
        endpoints.Add(Prefix + "clipboard.readText", json.EmptyRequest, json.String, (r, c, token) =>
            ServiceOperation<string>(c, token, async service =>
            {
                RequireService(service.SupportedCapabilities.ClipboardText, "Clipboard text");
                return (await service.ReadClipboardTextAsync(token).ConfigureAwait(false))!;
            }));
        endpoints.Add(Prefix + "clipboard.readHtml", json.EmptyRequest, json.String, (r, c, token) =>
            ServiceOperation<string>(c, token, async service =>
            {
                RequireService(service.SupportedCapabilities.ClipboardHtml, "Clipboard HTML");
                return (await service.ReadClipboardHtmlAsync(token).ConfigureAwait(false))!;
            }));
        endpoints.Add(Prefix + "clipboard.writeText", json.ClipboardTextRequest, json.Boolean, (r, c, token) =>
            ClipboardWriteOperation(c, token, capabilities => capabilities.ClipboardText,
                service => service.WriteClipboardTextAsync(ClipboardText(r.Text), token)));
        endpoints.Add(Prefix + "clipboard.writeHtml", json.ClipboardTextRequest, json.Boolean, (r, c, token) =>
            ClipboardWriteOperation(c, token, capabilities => capabilities.ClipboardHtml,
                service => service.WriteClipboardHtmlAsync(ClipboardText(r.Text), token)));
        endpoints.Add(Prefix + "clipboard.readImage", json.EmptyRequest, json.ImageInfo, async (r, c, token) =>
        {
            var image = await ServiceOperation(c, token, service =>
            {
                RequireService(service.SupportedCapabilities.ClipboardImage, "Clipboard images");
                return service.ReadClipboardImageAsync(token);
            }).ConfigureAwait(false);
            if (image is null) return null!;
            return await OnUi(c, token, () => new ImageInfo(Resources(c).Add(image, image.Pixels.Length), image.Width, image.Height)).ConfigureAwait(false);
        });
        endpoints.Add(Prefix + "clipboard.writeImage", json.ResourceRequest, json.Boolean, (r, c, token) =>
            ClipboardWriteOperation(c, token, capabilities => capabilities.ClipboardImage,
                service => service.WriteClipboardImageAsync(Resources(c).Get<PixelBuffer>(r.Token), token)));
        endpoints.Add(Prefix + "notifications.send", json.GuestNotificationRequest, json.NotificationReceipt, (r, c, token) =>
            SendNotification(r, c, token));
        endpoints.Add(Prefix + "shortcuts.register", json.ShortcutRegisterRequest, json.ResourceToken, (r, c, token) =>
            RegisterShortcut(r, c, token));
        endpoints.AddStream(Prefix + "shortcuts.events", json.ResourceRequest, json.GuestShortcutEvent, ShortcutEvents);
    }

    private static void RequireService(bool supported, string name)
    { if (!supported) throw new NotSupportedException(name + " are unavailable."); }
    private static void NotificationName(string value)
    {
        ValidateText(value, 128);
        if (value.Length == 0 || value is "." or ".." || value.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '.' and not '_' and not '-'))
            throw new ArgumentException("Notification names must be nonblank sound or theme tokens without paths or URLs.");
    }
    private ValueTask<NotificationReceipt> SendNotification(GuestNotificationRequest request, EndpointContext context, CancellationToken token) =>
        Session.InvokeForDocumentAsync(context, async _ =>
        {
            var service = notificationService ?? CreateServices();
            var retained = ReferenceEquals(notificationService, service);
            try
            {
                RequireService(service.SupportedCapabilities.Notifications, "Notifications");
                var applicationId = options.ApplicationId ?? throw new NotSupportedException("A trusted notification application identity was not configured.");
                Defined(request.Sound); Defined(request.ForegroundPresentation);
                if (request.Sound == NotificationSound.Named ? request.SoundName is null : request.SoundName is not null)
                    throw new ArgumentException("Only a named notification sound accepts and requires a sound name.");
                if (request.SoundName is not null) NotificationName(request.SoundName);
                if (request.IconName is not null) NotificationName(request.IconName);
                if (request.IconName is not null && request.ImageToken is not null) throw new ArgumentException("A notification accepts one theme icon or owned image.");
                var image = request.ImageToken is null ? null : Resources(context).Get<PixelBuffer>(request.ImageToken);
                if (image is { Width: > 256 } or { Height: > 256 }) throw new ArgumentException("Notification images cannot exceed 256 by 256 pixels.");
                var notification = new NotificationOptions { ApplicationId = applicationId,
                    Title = ValidateText(request.Title, 4096), Body = ValidateText(request.Body, 16 * 1024), Sound = request.Sound,
                    SoundName = request.SoundName, IconName = request.IconName, Icon = image, ForegroundPresentation = request.ForegroundPresentation };
                // Native receipt precedes asynchronous OS delivery; its presentation owner belongs to the application.
                notificationService ??= service;
                retained = true;
                return await service.SendNotificationAsync(notification, token).ConfigureAwait(false);
            }
            finally { if (!retained) await ReleaseServiceAsync(service).ConfigureAwait(false); }
        }, token);
    private static string ClipboardText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (Encoding.UTF8.GetByteCount(text) > 512 * 1024) throw new ArgumentException("Clipboard text exceeds 512 KiB.");
        return text;
    }
    private ValueTask<T> ServiceOperation<T>(EndpointContext context, CancellationToken token,
        Func<IDesktopServices, ValueTask<T>> operation) => Session.InvokeForDocumentAsync(context, async _ =>
    {
        var service = CreateServices();
        try { return await operation(service).ConfigureAwait(false); }
        finally
        {
            await ReleaseServiceAsync(service).ConfigureAwait(false);
        }
    }, token);

    private ValueTask<ResourceToken> RegisterShortcut(ShortcutRegisterRequest request, EndpointContext context, CancellationToken token) =>
        Session.InvokeForDocumentAsync(context, async _ =>
        {
            var shortcut = new Shortcut(request.Key, request.Modifiers);
            var parent = Target(context, request.WindowId).Host as INativeWindowHandle
                ?? throw new NotSupportedException("The shortcut parent has no native window.");
            var service = CreateServices();
            IReadOnlyList<IDesktopShortcutRegistration> registrations = [];
            var retained = false;
            try
            {
                RequireService(service.SupportedCapabilities.GlobalHotkeyActivation, "Global shortcuts");
                registrations = await service.RegisterShortcutsAsync(new[] { shortcut }, parent, token).ConfigureAwait(false);
                if (registrations.Count != 1) throw new InvalidOperationException("The native shortcut registration did not return one owner.");
                return await OnUi(context, token, () =>
                {
                    var resource = new GuestShortcut(service, registrations[0], ReleaseService);
                    var result = new ResourceToken(Resources(context).Add(resource, lifetime: resource));
                    retained = true; return result;
                }).ConfigureAwait(false);
            }
            finally
            {
                if (!retained)
                {
                    var cleanup = await Session.Dispatcher.InvokeSystemAsync(() =>
                    {
                        List<Exception>? failures = null;
                        foreach (var registration in registrations)
                        {
                            try { registration.Dispose(); }
                            catch (Exception error) { RecordCleanupFailure(error); (failures ??= []).Add(error); }
                        }
                        return AwaitCleanup(ReleaseService(service), failures is null ? null : new AggregateException("Shortcut detach failed.", failures));
                    }).ConfigureAwait(false);
                    await cleanup.ConfigureAwait(false);
                }
            }
        }, token);

    private async IAsyncEnumerable<GuestShortcutEvent> ShortcutEvents(ResourceRequest request, EndpointContext context,
        [EnumeratorCancellation] CancellationToken token)
    {
        using var events = new BoundedEvents<GuestShortcutEvent>();
        GuestShortcut? shortcut = null;
        var detached = false;
        var releaseAttached = false;
        void Pressed() => events.Publish(new(ShortcutEventState.Pressed));
        void Released() => events.Publish(new(ShortcutEventState.Released));
        void Detach()
        {
            if (detached) return;
            detached = true;
            shortcut!.Registration.Activated -= Pressed;
            if (releaseAttached) shortcut.Registration.Released -= Released;
            shortcut.Closed -= Detach; events.Dispose();
        }
        await OnUi(context, token, () =>
        {
            shortcut = Resources(context).Get<GuestShortcut>(request.Token);
            shortcut.Registration.Activated += Pressed;
            if (shortcut.Service.SupportedCapabilities.GlobalHotkeyRelease)
            { shortcut.Registration.Released += Released; releaseAttached = true; }
            shortcut.Closed += Detach; return true;
        }).ConfigureAwait(false);
        try { await foreach (var item in events.Read(token).ConfigureAwait(false)) yield return item; }
        finally { await Session.Dispatcher.InvokeSystemAsync(() => { Detach(); return true; }).ConfigureAwait(false); }
    }
    private sealed class GuestShortcut(IDesktopServices service, IDesktopShortcutRegistration registration,
        Func<IDesktopServices, Task> release) : IDisposable, IGuestResourceCleanup
    {
        public IDesktopServices Service { get; } = service;
        public IDesktopShortcutRegistration Registration { get; } = registration;
        public event Action? Closed;
        public Task Cleanup { get; private set; } = Task.CompletedTask;
        public void Dispose() { try { Closed?.Invoke(); Registration.Dispose(); } finally { Cleanup = release(Service); } }
    }
}
