namespace NetWiv.Desktop.Extensions;

/// <summary>New app-specific paths only. The host supplies the packaged resource directory explicitly.</summary>
public sealed record AppDirectories(string Config, string Data, string Cache, string? Runtime, string Resources)
{
    public static AppDirectories Create(string applicationId, string resourcesDirectory)
    {
        if (string.IsNullOrWhiteSpace(applicationId) || applicationId.Length > 128 ||
            applicationId.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_')) || applicationId is "." or "..")
            throw new ArgumentException("The application ID must be an ASCII identifier, not a path.", nameof(applicationId));
        if (!Path.IsPathFullyQualified(resourcesDirectory)) throw new ArgumentException("The resource directory must be absolute.", nameof(resourcesDirectory));
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string config, data, cache;
        string? runtime;
        if (OperatingSystem.IsWindows())
        {
            config = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            data = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            cache = Path.Combine(data, applicationId, "Cache");
            runtime = Path.Combine(data, applicationId, "Runtime");
        }
        else if (OperatingSystem.IsMacOS())
        {
            config = Path.Combine(home, "Library", "Application Support");
            data = config;
            cache = Path.Combine(home, "Library", "Caches", applicationId);
            runtime = null;
        }
        else if (OperatingSystem.IsLinux())
        {
            config = Xdg("XDG_CONFIG_HOME", Path.Combine(home, ".config"));
            data = Xdg("XDG_DATA_HOME", Path.Combine(home, ".local", "share"));
            cache = Path.Combine(Xdg("XDG_CACHE_HOME", Path.Combine(home, ".cache")), applicationId);
            runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } path && Path.IsPathFullyQualified(path)
                ? Path.Combine(path, applicationId) : null;
        }
        else throw new PlatformNotSupportedException("App directories are supported on Windows, Linux and macOS.");
        return new(Path.Combine(config, applicationId), Path.Combine(data, applicationId), cache, runtime, Path.GetFullPath(resourcesDirectory));
    }

    private static string Xdg(string name, string fallback) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } path && Path.IsPathFullyQualified(path) ? path : fallback;
}

public enum DesktopOperatingSystem { Windows, Linux, MacOS }
public static class DesktopEnvironment
{
    public static DesktopOperatingSystem OperatingSystem => System.OperatingSystem.IsWindows() ? DesktopOperatingSystem.Windows
        : System.OperatingSystem.IsLinux() ? DesktopOperatingSystem.Linux : System.OperatingSystem.IsMacOS() ? DesktopOperatingSystem.MacOS
        : throw new PlatformNotSupportedException();
    public static System.Runtime.InteropServices.Architecture Architecture => System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture;
    public static Version RuntimeVersion => Environment.Version;
    public static string NewLine => Environment.NewLine;
    public static Version OSVersion => Environment.OSVersion.Version;
    public static string Locale => System.Globalization.CultureInfo.CurrentCulture.Name;
    public static string UILocale => System.Globalization.CultureInfo.CurrentUICulture.Name;
}
