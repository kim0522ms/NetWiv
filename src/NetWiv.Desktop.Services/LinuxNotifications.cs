using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace NetWiv.Desktop.Services;

public sealed partial class LinuxDesktopServices
{
    /// <summary>Submits to org.freedesktop.Notifications; a receipt does not establish visible presentation.</summary>
    public async ValueTask<NotificationReceipt> SendNotificationAsync(NotificationOptions options, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var parameters = LinuxNotificationPayload.Build(options);
        VerifyAlive();
        var guard = UiExecutionContext.Capture();
        return await Task.Run(() =>
        {
            using var bus = new LinuxBus(token);
            guard.Validate();
            if (options.Sound == NotificationSound.Named || options.Icon is not null)
            {
                var capabilities = LinuxNotificationPayload.GetCapabilities(bus);
                if (options.Sound == NotificationSound.Named && !capabilities.Contains("sound"))
                    throw new NotSupportedException("The notification server does not advertise sound support.");
                if (options.Icon is not null && !capabilities.Contains("icon-static") && !capabilities.Contains("icon-multi"))
                    throw new NotSupportedException("The notification server does not advertise image support.");
            }
            VerifyAlive();
            guard.Validate();
            var result = bus.Call("org.freedesktop.Notifications", "/org/freedesktop/Notifications", "org.freedesktop.Notifications", "Notify",
                parameters);
            try
            {
                if (LinuxNative.Utf8(LinuxNotificationNative.g_variant_get_type_string(result)) != "(u)")
                    throw new InvalidDataException("The notification server returned an invalid receipt type.");
                var id = LinuxNative.g_variant_get_child_value(result, 0);
                try
                {
                    var value = LinuxNative.g_variant_get_uint32(id);
                    if (value == 0) throw new InvalidDataException("The notification server returned an invalid zero receipt.");
                    return new NotificationReceipt(value.ToString(CultureInfo.InvariantCulture));
                }
                finally { LinuxNative.g_variant_unref(id); }
            }
            finally { LinuxNative.g_variant_unref(result); }
        }, token).ConfigureAwait(false);
    }
    private void VerifyAlive() => ObjectDisposedException.ThrowIf(disposed, this);
}

internal static class LinuxNotificationPayload
{
    internal static string Build(NotificationOptions options)
    {
        options.Validate();
        if (options.ForegroundPresentation != NotificationForegroundPresentation.Banner)
            throw new PlatformNotSupportedException("Foreground notification presentation policy is supported only on macOS.");
        var hints = new List<string>();
        if (options.Sound == NotificationSound.Silent) hints.Add("'suppress-sound': <true>");
        else if (options.Sound == NotificationSound.Named) hints.Add("'sound-name': <" + LinuxBus.Quote(options.SoundName!) + ">");
        if (options.Icon is { } icon)
        {
            var bytes = new StringBuilder(icon.Pixels.Length * 5);
            foreach (var value in icon.Pixels.Span)
            {
                if (bytes.Length != 0) bytes.Append(',');
                bytes.Append("0x").Append(value.ToString("X2", CultureInfo.InvariantCulture));
            }
            hints.Add("'image-data': <(" + icon.Width.ToString(CultureInfo.InvariantCulture) + ", " +
                icon.Height.ToString(CultureInfo.InvariantCulture) + ", " + icon.Stride.ToString(CultureInfo.InvariantCulture) +
                ", true, 8, 4, @ay [" + bytes + "])>");
        }
        return "(" + LinuxBus.Quote(options.ApplicationId) + ", uint32 0, " + LinuxBus.Quote(options.IconName ?? "") + ", " +
            LinuxBus.Quote(options.Title) + ", " + LinuxBus.Quote(options.Body) + ", @as [], @a{sv} {" + string.Join(", ", hints) + "}, int32 -1)";
    }

    internal static HashSet<string> GetCapabilities(LinuxBus bus)
    {
        var result = bus.Call("org.freedesktop.Notifications", "/org/freedesktop/Notifications", "org.freedesktop.Notifications", "GetCapabilities", "()");
        try
        {
            if (LinuxNative.Utf8(LinuxNotificationNative.g_variant_get_type_string(result)) != "(as)")
                throw new InvalidDataException("The notification server returned an invalid capability type.");
            var array = LinuxNative.g_variant_get_child_value(result, 0);
            try
            {
                var capabilities = new HashSet<string>(StringComparer.Ordinal);
                var count = LinuxNotificationNative.g_variant_n_children(array);
                if (count > 256) throw new InvalidDataException("The notification capability list exceeds the supported bound.");
                for (nuint index = 0; index < count; index++)
                {
                    var item = LinuxNative.g_variant_get_child_value(array, index);
                    try
                    {
                        var text = LinuxNative.g_variant_get_string(item, out var length);
                        if (length > 128) throw new InvalidDataException("A notification capability exceeds the supported name bound.");
                        capabilities.Add(LinuxNative.Utf8(text));
                    }
                    finally { LinuxNative.g_variant_unref(item); }
                }
                return capabilities;
            }
            finally { LinuxNative.g_variant_unref(array); }
        }
        finally { LinuxNative.g_variant_unref(result); }
    }
}
internal static partial class LinuxNotificationNative
{
    [LibraryImport(LinuxNative.Glib)] internal static partial nuint g_variant_n_children(nint value);
    [LibraryImport(LinuxNative.Glib)] internal static partial nint g_variant_get_type_string(nint value);
}

internal sealed class LinuxBus : IDisposable
{
    internal sealed class RemoteFailure(string name, Exception cause) : InvalidOperationException(cause.Message, cause)
    { internal string Name { get; } = name; }
    internal static bool HasName(string name)
    {
        try
        {
            using var bus = new LinuxBus(CancellationToken.None);
            var result = bus.Call("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "NameHasOwner", "(" + Quote(name) + ",)");
            try
            {
                var value = LinuxNative.g_variant_get_child_value(result, 0);
                try { return LinuxNative.g_variant_get_boolean(value) != 0; }
                finally { LinuxNative.g_variant_unref(value); }
            }
            finally { LinuxNative.g_variant_unref(result); }
        }
        catch (InvalidOperationException) { return false; }
    }
    internal nint Connection { get; }
    private readonly nint cancellable;
    private readonly CancellationTokenRegistration cancellation;
    private readonly CancellationToken token;
    internal LinuxBus(CancellationToken token)
    {
        this.token = token;
        token.ThrowIfCancellationRequested();
        cancellable = LinuxNative.g_cancellable_new();
        cancellation = token.Register(() => LinuxNative.g_cancellable_cancel(cancellable));
        Connection = LinuxNative.g_bus_get_sync(2, cancellable, out var error);
        if (Connection == 0)
        {
            cancellation.Dispose(); LinuxNative.g_object_unref(cancellable);
            throw LinuxNative.Error(error, "The session D-Bus is unavailable");
        }
        LinuxNative.g_dbus_connection_set_exit_on_close(Connection, 0);
    }
    internal nint Call(string bus, string path, string iface, string method, string parameters)
    {
        var value = LinuxNative.g_variant_parse(0, parameters, 0, 0, out var parseError);
        if (value == 0) throw LinuxNative.Error(parseError, "Invalid D-Bus parameters");
        value = LinuxNative.g_variant_ref_sink(value);
        try
        {
            var result = LinuxNative.g_dbus_connection_call_sync(Connection, bus, path, iface, method, value, 0, 0, 15000, cancellable, out var error);
            if (result == 0)
            {
                var remote = LinuxNative.g_dbus_error_get_remote_error(error);
                string name;
                try { name = LinuxNative.Utf8(remote); }
                finally { if (remote != 0) LinuxNative.g_free(remote); }
                var failure = LinuxNative.Error(error, iface + "." + method);
                token.ThrowIfCancellationRequested();
                throw name.Length == 0 ? failure : new RemoteFailure(name, failure);
            }
            return result;
        }
        finally { LinuxNative.g_variant_unref(value); }
    }
    internal static string Quote(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Contains('\0')) throw new ArgumentException("D-Bus strings cannot contain NUL.", nameof(value));
        return "'" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal) + "'";
    }
    internal void Cancel() => LinuxNative.g_cancellable_cancel(cancellable);
    public void Dispose()
    {
        cancellation.Dispose();
        LinuxNative.g_object_unref(Connection);
        LinuxNative.g_object_unref(cancellable);
    }
}
