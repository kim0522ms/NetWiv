using System.Globalization;
using System.Runtime.InteropServices;

namespace NetWiv.Desktop.Services;

public sealed partial class LinuxDesktopServices
{
    private string? launcherId;
    private double? launcherProgress;
    private long? launcherCount;
    private LinuxBus? launcherBus;

    /// <summary>Whether the current desktop advertises the Unity LauncherEntry protocol.</summary>
    public bool IsLauncherAvailable { get { VerifyAccess(); return LinuxBus.HasName("com.canonical.Unity"); } }

    /// <summary>Sets the application icon's progress (0 through 1) or clears it with null.</summary>
    public void SetLauncherProgress(string desktopFileId, double? progress)
    {
        if (progress is { } value && (!double.IsFinite(value) || value is < 0 or > 1))
            throw new ArgumentOutOfRangeException(nameof(progress));
        UpdateLauncher(desktopFileId, progress, launcherCount);
    }

    /// <summary>Sets the application icon's numeric badge or clears it with null.</summary>
    public void SetLauncherBadge(string desktopFileId, long? count)
    {
        if (count is < 0) throw new ArgumentOutOfRangeException(nameof(count));
        UpdateLauncher(desktopFileId, launcherProgress, count);
    }

    private void UpdateLauncher(string desktopFileId, double? progress, long? count)
    {
        VerifyAccess();
        ArgumentException.ThrowIfNullOrEmpty(desktopFileId);
        if (!desktopFileId.EndsWith(".desktop", StringComparison.Ordinal) || desktopFileId.Length <= 8 ||
            desktopFileId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-')))
            throw new ArgumentException("Expected a desktop file ID, for example org.example.App.desktop.", nameof(desktopFileId));
        if (launcherId is not null && launcherId != desktopFileId)
            throw new InvalidOperationException("Clear both launcher indicators before changing the desktop file ID.");
        if (!IsLauncherAvailable) throw new PlatformNotSupportedException("This desktop does not advertise Unity LauncherEntry.");
        launcherBus ??= new(CancellationToken.None);
        try
        {
            EmitLauncherUpdate(desktopFileId, progress, count);
            launcherProgress = progress;
            launcherCount = count;
            launcherId = progress is null && count is null ? null : desktopFileId;
        }
        finally
        {
            if (launcherId is null) { launcherBus.Dispose(); launcherBus = null; }
        }
    }

    private void EmitLauncherUpdate(string desktopFileId, double? progress, long? count)
    {
        var properties = "'progress-visible': <" + (progress.HasValue ? "true" : "false") +
            ">, 'progress': <double " + (progress ?? 0).ToString("R", CultureInfo.InvariantCulture) +
            ">, 'count-visible': <" + (count.HasValue ? "true" : "false") + ">, 'count': <int64 " +
            (count ?? 0).ToString(CultureInfo.InvariantCulture) + ">";
        var payload = LinuxNative.g_variant_parse(0, "('application://" + desktopFileId + "', {" + properties + "})", 0, 0, out var error);
        if (payload == 0) throw LinuxNative.Error(error, "Invalid launcher update");
        payload = LinuxNative.g_variant_ref_sink(payload);
        try
        {
            if (g_dbus_connection_emit_signal(launcherBus!.Connection, 0, "/com/canonical/Unity/LauncherEntry",
                "com.canonical.Unity.LauncherEntry", "Update", payload, out error) == 0)
                throw LinuxNative.Error(error, "LauncherEntry update");
            if (progress is null && count is null && g_dbus_connection_flush_sync(launcherBus.Connection, 0, out error) == 0)
                throw LinuxNative.Error(error, "LauncherEntry clear");
        }
        finally { LinuxNative.g_variant_unref(payload); }
    }

    private void ReleaseLauncher()
    {
        if (launcherBus is null) return;
        try { if (launcherId is not null) EmitLauncherUpdate(launcherId, null, null); }
        catch (InvalidOperationException) { /* Session bus shutdown also retires this sender. */ }
        finally { launcherBus.Dispose(); launcherBus = null; }
    }

    [LibraryImport(LinuxNative.Gio)]
    private static partial int g_dbus_connection_flush_sync(nint connection, nint cancellable, out nint error);

    [LibraryImport(LinuxNative.Gio, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int g_dbus_connection_emit_signal(nint connection, nint destination, string path,
        string @interface, string name, nint parameters, out nint error);
}
