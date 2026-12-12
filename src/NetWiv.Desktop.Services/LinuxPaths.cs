using System.Runtime.InteropServices;

namespace NetWiv.Desktop.Services;

public sealed partial class LinuxDesktopServices
{
    public string GetDirectory(DesktopFolder folder, string? applicationId = null)
    {
        VerifyAlive();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string Base(string variable, string suffix) => Environment.GetEnvironmentVariable(variable) is { } path && Path.IsPathFullyQualified(path) ? path : Path.Combine(home, suffix);
        if (folder is DesktopFolder.Config or DesktopFolder.Data or DesktopFolder.Cache or DesktopFolder.Runtime or DesktopFolder.AppLog)
        {
            var directories = GetDirectories(applicationId ?? throw new ArgumentException("An application identity is required for an application directory.", nameof(applicationId)));
            return folder switch { DesktopFolder.Config => directories.Config, DesktopFolder.Data => directories.Data, DesktopFolder.Cache => directories.Cache, DesktopFolder.AppLog => Path.Combine(directories.Cache, "logs"), _ => directories.Runtime };
        }
        var special = folder switch
        {
            DesktopFolder.Desktop => 0, DesktopFolder.Documents => 1, DesktopFolder.Downloads => 2,
            DesktopFolder.Music => 4, DesktopFolder.Pictures => 5, DesktopFolder.Videos => 7, DesktopFolder.Public => 3, DesktopFolder.Templates => 6, _ => -1
        };
        if (special >= 0)
        {
            // GLib reads user-dirs.dirs without evaluating shell input. Disabled/missing folders fall back to HOME.
            var value = LinuxPathNative.g_get_user_special_dir(special);
            return value == 0 ? home : LinuxNative.Utf8(value);
        }
        return folder switch
        {
            DesktopFolder.Home => home,
            DesktopFolder.LocalData or DesktopFolder.RoamingData => Base("XDG_DATA_HOME", ".local/share"),
            DesktopFolder.Executable => Base("XDG_BIN_HOME", ".local/bin"),
            DesktopFolder.Font => Path.Combine(Base("XDG_DATA_HOME", ".local/share"), "fonts"),
            DesktopFolder.Resources => AppContext.BaseDirectory,
            DesktopFolder.Temp => Path.GetTempPath(),
            _ => throw new ArgumentOutOfRangeException(nameof(folder))
        };
    }
}
internal static partial class LinuxPathNative
{
    [LibraryImport("libglib-2.0.so.0")] internal static partial nint g_get_user_special_dir(int directory);
}
