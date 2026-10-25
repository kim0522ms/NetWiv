using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;

namespace NetWiv.Desktop.Integration;

public enum IntegrationPlatform { Windows, Linux, MacOS }
public sealed record IntegrationLocations(string DataDirectory, string ConfigurationDirectory, string HomeDirectory)
{
    /// <summary>Optional trusted destination for Windows Start menu shortcuts. Null selects the current user's Programs known folder.</summary>
    public string? WindowsProgramsDirectory { get; init; }
    public static IntegrationLocations CurrentUser() => new(
        Path.GetFullPath(Environment.GetEnvironmentVariable("XDG_DATA_HOME") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share")),
        Path.GetFullPath(Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config")),
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
}

public sealed record IntegrationSupport(bool SingleInstance, bool Autostart, bool ProtocolCandidates, bool OpenWithCandidates,
    bool RuntimeProtocolRemoval, bool ChangesDefaultHandlers);

public static partial class RegistrationPlans
{
    public static IntegrationSupport Capabilities(IntegrationPlatform platform) => platform switch
    {
        IntegrationPlatform.Windows or IntegrationPlatform.Linux => new(true, true, true, true, true, false),
        IntegrationPlatform.MacOS => new(true, true, true, true, false, false),
        _ => throw new ArgumentOutOfRangeException(nameof(platform)),
    };

    /// <summary>Produces reviewable owned artifacts; constructing a plan has no OS side effects.</summary>
    public static RegistrationPlan Create(DesktopAppIdentity identity, AppIntegrationDeclaration declaration,
        IntegrationPlatform platform, IntegrationLocations? locations = null, Action? refresh = null)
    {
        locations ??= IntegrationLocations.CurrentUser();
        foreach (var path in new[] { locations.DataDirectory, locations.ConfigurationDirectory, locations.HomeDirectory })
            if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("Registration locations must be absolute.");
        List<RegistrationArtifact> artifacts = [];
        if (declaration.WindowsNotificationShortcut && platform != IntegrationPlatform.Windows)
            throw new PlatformNotSupportedException("Windows notification shortcuts can only be registered on Windows.");
        void Add(string address, string value) => artifacts.Add(new(address, Encoding.UTF8.GetBytes(value)));
        var command = string.Join(' ', new[] { identity.ExecutablePath }.Concat(identity.FixedArguments).Select(QuoteWindows));
        var hasHandlers = declaration.Protocols.Count != 0 || declaration.FileAssociations.Count != 0;
        switch (platform)
        {
            case IntegrationPlatform.Windows:
                if (declaration.WindowsNotificationShortcut)
                    artifacts.Add(WindowsNotificationShortcut.Create(identity, locations.WindowsProgramsDirectory));
                var progId = identity.Identifier + ".Open";
                if (hasHandlers)
                {
                    Add(@"registry:Software\Classes\" + progId + "|", identity.DisplayName);
                    Add(@"registry:Software\Classes\" + progId + "|NetWiv.Owner", identity.Owner);
                    Add(@"registry:Software\Classes\" + progId + @"\shell\open\command|", command + " \"%1\"");
                }
                foreach (var protocol in declaration.Protocols)
                {
                    // Application-specific ProgID is an available candidate, not a takeover of protocol defaults.
                    var handler = identity.Identifier + ".Protocol." + protocol;
                    Add(@"registry:Software\Classes\" + handler + "|", "URL:" + identity.DisplayName);
                    Add(@"registry:Software\Classes\" + handler + "|URL Protocol", "");
                    Add(@"registry:Software\Classes\" + handler + "|NetWiv.Owner", identity.Owner);
                    Add(@"registry:Software\Classes\" + handler + @"\shell\open\command|", command + " \"%1\"");
                    Add(@"registry:Software\" + identity.Identifier + @"\Capabilities\URLAssociations|" + protocol, handler);
                }
                foreach (var association in declaration.FileAssociations)
                {
                    Add(@"registry:Software\Classes\" + association.Extension + @"\OpenWithProgids|" + progId, "");
                    Add(@"registry:Software\" + identity.Identifier + @"\Capabilities\FileAssociations|" + association.Extension, progId);
                }
                if (hasHandlers)
                {
                    Add(@"registry:Software\" + identity.Identifier + @"\Capabilities|ApplicationName", identity.DisplayName);
                    Add(@"registry:Software\" + identity.Identifier + @"\Capabilities|ApplicationDescription", identity.DisplayName);
                    Add(@"registry:Software\RegisteredApplications|" + identity.Identifier, @"Software\" + identity.Identifier + @"\Capabilities");
                }
                if (declaration.AutostartArguments is not null)
                    Add(@"registry:Software\Microsoft\Windows\CurrentVersion\Run|" + identity.Identifier,
                        command + JoinArguments(declaration.AutostartArguments, QuoteWindows));
                return new(identity, artifacts.AsReadOnly(), refresh ?? (OperatingSystem.IsWindows() ? NotifyWindows : null));
            case IntegrationPlatform.Linux:
                if (identity.ExecutablePath.Contains('=')) throw new ArgumentException("Desktop Exec executable paths cannot contain '='.");
                if (hasHandlers)
                {
                    Add("file:" + Path.Combine(locations.DataDirectory, "applications", identity.Identifier + ".desktop"),
                        DesktopEntry(identity, declaration, null));
                    if (declaration.FileAssociations.Count != 0)
                    {
                        XNamespace ns = "http://www.freedesktop.org/standards/shared-mime-info";
                        var xml = new XDocument(new XElement(ns + "mime-info", declaration.FileAssociations.GroupBy(x => x.MimeType).Select(group =>
                            new XElement(ns + "mime-type", new XAttribute("type", group.Key), new XElement(ns + "comment", group.First().Description ?? identity.DisplayName),
                                group.Select(file => new XElement(ns + "glob", new XAttribute("pattern", "*" + file.Extension)))))));
                        Add("file:" + Path.Combine(locations.DataDirectory, "mime", "packages", identity.Identifier + ".xml"), xml.ToString());
                    }
                }
                if (declaration.AutostartArguments is not null)
                    Add("file:" + Path.Combine(locations.ConfigurationDirectory, "autostart", identity.Identifier + ".desktop"),
                        DesktopEntry(identity, null, declaration.AutostartArguments));
                return new(identity, artifacts.AsReadOnly(), refresh ?? (OperatingSystem.IsLinux() ? () => RefreshLinux(locations) : null));
            case IntegrationPlatform.MacOS:
                if (hasHandlers)
                    throw new PlatformNotSupportedException("macOS protocol and document declarations belong to the signed application bundle; use RegisterMacBundle for an installed matching bundle.");
                if (declaration.AutostartArguments is not null)
                {
                    var values = new XElement("dict", new XElement("key", "Label"), new XElement("string", identity.Identifier),
                        new XElement("key", "ProgramArguments"), new XElement("array", new[] { identity.ExecutablePath }.Concat(identity.FixedArguments)
                            .Concat(declaration.AutostartArguments).Select(value => new XElement("string", value))),
                        new XElement("key", "RunAtLoad"), new XElement("true"), new XElement("key", "NetWivOwner"), new XElement("string", identity.Owner));
                    var plist = new XDocument(new XDeclaration("1.0", "UTF-8", null), new XElement("plist", new XAttribute("version", "1.0"), values));
                    Add("file:" + Path.Combine(locations.HomeDirectory, "Library", "LaunchAgents", identity.Identifier + ".plist"), plist.ToString());
                }
                return new(identity, artifacts.AsReadOnly(), refresh);
            default: throw new ArgumentOutOfRangeException(nameof(platform));
        }
    }

    private static string JoinArguments(IEnumerable<string> args, Func<string, string> quote) => string.Concat(args.Select(argument => " " + quote(argument)));
    private static string DesktopEntry(DesktopAppIdentity identity, AppIntegrationDeclaration? declaration, IReadOnlyList<string>? startup)
    {
        var command = string.Join(' ', new[] { identity.ExecutablePath }.Concat(identity.FixedArguments).Concat(startup ?? []).Select(QuoteDesktop));
        var mimeTypes = declaration is null ? [] : declaration.Protocols.Select(x => "x-scheme-handler/" + x).Concat(declaration.FileAssociations.Select(x => x.MimeType)).Distinct(StringComparer.Ordinal).ToArray();
        return "[Desktop Entry]\nType=Application\nName=" + identity.DisplayName.Replace("\\", "\\\\") + "\nExec=" + command +
            (declaration is null ? "" : " %U") + "\nTerminal=false\nX-NetWiv-Owner=" + identity.Owner + "\n" +
            (mimeTypes.Length == 0 ? "" : "MimeType=" + string.Join(';', mimeTypes) + ";\n");
    }

    internal static string QuoteWindows(string value)
    {
        var result = new StringBuilder("\""); var slashes = 0;
        foreach (var character in value)
        {
            if (character == '\\') { slashes++; continue; }
            result.Append('\\', character == '"' ? slashes * 2 + 1 : slashes); slashes = 0; result.Append(character);
        }
        result.Append('\\', slashes * 2); return result.Append('"').ToString();
    }

    internal static string QuoteDesktop(string value)
    {
        var escaped = value.Replace("%", "%%").Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("$", "\\$").Replace("`", "\\`");
        return "\"" + escaped.Replace("\\", "\\\\") + "\"";
    }

    private static void RefreshLinux(IntegrationLocations locations)
    {
        var applications = Path.Combine(locations.DataDirectory, "applications");
        if (Directory.Exists(applications)) Run("update-desktop-database", applications);
        var mime = Path.Combine(locations.DataDirectory, "mime");
        if (Directory.Exists(mime)) Run("update-mime-database", mime);
    }

    internal static void Run(string executable, params string[] arguments)
    {
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new IOException("Could not start application registration utility.");
        var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(15000)) { process.Kill(entireProcessTree: true); throw new TimeoutException("Application registration utility timed out."); }
        Task.WhenAll(output, error).GetAwaiter().GetResult();
        if (process.ExitCode != 0) throw new IOException("Application registration utility failed.");
    }

    private static void NotifyWindows() => SHChangeNotify(0x08000000, 0, 0, 0);
    [LibraryImport("shell32.dll")]
    private static partial void SHChangeNotify(uint eventId, uint flags, nint item1, nint item2);
}
