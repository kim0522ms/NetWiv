using System.Text;
using System.Text.RegularExpressions;

namespace NetWiv.Toolchain;

public sealed partial class ApplicationIdentity
{
    public string Identifier { get; set; } = "com.example.app";
    public string Name { get; set; } = "NetWiv";
    public string Version { get; set; } = "1.0.0";
    public string Publisher { get; set; } = "Application publisher";
    public string Description { get; set; } = "Desktop application";
    public string ExecutableName { get; set; } = "App";
    public string? WindowsIcon { get; set; }
    public string? LinuxIcon { get; set; }
    public string? MacOSIcon { get; set; }
    public ApplicationIntegration Integration { get; set; } = new();

    public void Validate(string directory)
    {
        if (Identifier is null || Identifier.Length > 200 || !IdentifierPattern().IsMatch(Identifier))
            throw new InvalidDataException("application.identifier must be a reverse-DNS ASCII identifier.");
        foreach (var value in new[] { Name, Publisher, Description })
            if (string.IsNullOrWhiteSpace(value) || value.Length > 200 || value.Any(char.IsControl))
                throw new InvalidDataException("Application display metadata must be nonempty single-line text of at most 200 characters.");
        if (ExecutableName is null || !ExecutablePattern().IsMatch(ExecutableName) || ExecutableName.Length > 80 ||
            ExecutableName.Split('.')[0].ToUpperInvariant() is "CON" or "NUL" or "PRN" or "AUX" ||
            Regex.IsMatch(ExecutableName, "^(COM|LPT)[1-9](\\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            throw new InvalidDataException("application.executableName must be a portable ASCII basename.");
        if (Version is null || !VersionPattern().IsMatch(Version) ||
            Version.Split('.').Any(part => !ushort.TryParse(part, out _)))
            throw new InvalidDataException("application.version must have three numeric components in the range 0..65535.");
        ValidateIcon(WindowsIcon, ".ico"); ValidateIcon(MacOSIcon, ".icns");
        if (LinuxIcon is not null && Path.GetExtension(LinuxIcon).ToLowerInvariant() is not (".png" or ".svg"))
            throw new InvalidDataException("application.linuxIcon must be PNG or SVG.");
        if (LinuxIcon is not null) RequireFile(directory, LinuxIcon);
        (Integration ?? throw new InvalidDataException("application.integration must be an object.")).Validate();
        if (Integration.WindowsNotificationShortcut && Identifier.Length > 128)
            throw new InvalidDataException("Windows notification shortcut application identifiers cannot exceed 128 characters.");
        void ValidateIcon(string? icon, string extension)
        {
            if (icon is null) return;
            if (!icon.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The configured platform icon has an unsupported format.");
            RequireFile(directory, icon);
        }
    }

    internal static string RequireFile(string directory, string relative)
    {
        var path = DesktopConfiguration.ResolveChild(directory, relative);
        if (!File.Exists(path)) throw new InvalidDataException("A configured application file does not exist.");
        return path;
    }

    [GeneratedRegex("^[a-zA-Z][a-zA-Z0-9-]*(?:\\.[a-zA-Z][a-zA-Z0-9-]*)+$", RegexOptions.CultureInvariant)] private static partial Regex IdentifierPattern();
    [GeneratedRegex("^[A-Za-z][A-Za-z0-9_-]*$", RegexOptions.CultureInvariant)] private static partial Regex ExecutablePattern();
    [GeneratedRegex("^(0|[1-9][0-9]*)\\.(0|[1-9][0-9]*)\\.(0|[1-9][0-9]*)$", RegexOptions.CultureInvariant)] private static partial Regex VersionPattern();
}

public sealed class IpcDeployment
{
    public string IdentifierMode { get; set; } = "named";
    public string ArgumentMode { get; set; } = "named";
    public string FieldMode { get; set; } = "explicit";
    public string UnresolvedReferences { get; set; } = "error";
}

public sealed class DeploymentConfiguration
{
    /// <summary>Publish neutral runtime identities, bridge assets and paths, and verify the executable.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool WhiteLabel { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool ProtectAssets { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IpcDeployment? Ipc { get; set; }
    public string[] Formats { get; set; } = [];
    public string[] Resources { get; set; } = [];
    public string License { get; set; } = "Proprietary";
    public WindowsDeployment Windows { get; set; } = new();
    public MacOSDeployment MacOS { get; set; } = new();
    public string? AppImageRuntime { get; set; }

    public void Validate(string directory)
    {
        if (Ipc is not null && (Ipc.IdentifierMode is not ("named" or "opaque") || Ipc.UnresolvedReferences != "error" ||
            Ipc.ArgumentMode is not ("named" or "opaque") || Ipc.FieldMode is not ("explicit" or "all")))
            throw new InvalidDataException("deployment.ipc requires identifierMode named or opaque, argumentMode named or opaque, fieldMode explicit or all and unresolvedReferences error.");
        if (Formats is null || Formats.Any(value => value is not ("msi" or "nsis" or "deb" or "rpm" or "appimage" or "app" or "dmg")))
            throw new InvalidDataException("deployment.formats contains an unsupported format.");
        DeploymentResources.Validate(directory, Resources);
        if (string.IsNullOrWhiteSpace(License) || License.Length > 100 || License.Any(character => char.IsControl(character) || character is '%' or '"'))
            throw new InvalidDataException("deployment.license must be single-line literal text.");
        (Windows ?? throw new InvalidDataException("deployment.windows must be an object.")).Validate();
        (MacOS ?? throw new InvalidDataException("deployment.macOS must be an object.")).Validate(directory);
        if (AppImageRuntime is not null) ApplicationIdentity.RequireFile(directory, AppImageRuntime);
    }
}

public sealed class WindowsDeployment
{
    public string Scope { get; set; } = "currentUser";
    public bool AllowDirectorySelection { get; set; }
    public string? ShortcutName { get; set; }
    public string[] Arguments { get; set; } = [];
    public string WorkingDirectory { get; set; } = ".";
    public bool? Desktop { get; set; }
    public bool StartMenu { get; set; } = true;
    public ToolCommand? SignCommand { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public bool PerMachine => Scope == "perMachine";
    [System.Text.Json.Serialization.JsonIgnore] public string RegistryHive => PerMachine ? "HKLM" : "HKCU";
    [System.Text.Json.Serialization.JsonIgnore] public string CommandLine => string.Join(" ", Arguments.Select(QuoteArgument));

    internal void Validate()
    {
        if (Scope is not ("currentUser" or "perMachine")) throw new InvalidDataException("deployment.windows.scope must be currentUser or perMachine.");
        if (SignCommand is not null)
        {
            SignCommand.Validate();
            if (!SignCommand.Arguments.Any(argument => argument.Contains("{file}", StringComparison.Ordinal)))
                throw new InvalidDataException("The Windows sign command must include a {file} argument placeholder.");
        }
        if (Arguments is null || Arguments.Any(value => value is null || value.Any(char.IsControl)) || CommandLine.Length > 1000 || CommandLine.Count(c => c == '%') > 1)
            throw new InvalidDataException("Installer shortcut arguments must be bounded literal Windows arguments.");
        if (ShortcutName is not null && (ShortcutName.Length > 115 || ShortcutName.Any(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c)) || ShortcutName.EndsWith('.') || ShortcutName.EndsWith(' ')))
            throw new InvalidDataException("Installer shortcutName must be a portable filename of at most 115 characters.");
        if (WorkingDirectory is null || WorkingDirectory != "." && WorkingDirectory.Replace('\\', '/').Split('/').Any(part =>
            part is "" or "." or ".." || part.Any(c => char.IsControl(c) || "<>:\"|?*".Contains(c))))
            throw new InvalidDataException("Installer workingDirectory must stay within the installed payload.");
    }

    // Windows CRT quoting preserves empty arguments, embedded quotes and trailing slashes.
    internal static string QuoteArgument(string value)
    {
        var result = new StringBuilder("\""); var slashes = 0;
        foreach (var character in value)
        {
            if (character == '\\') { slashes++; continue; }
            result.Append('\\', character == '"' ? slashes * 2 + 1 : slashes).Append(character); slashes = 0;
        }
        return result.Append('\\', slashes * 2).Append('"').ToString();
    }
}

public sealed class ApplicationIntegration
{
    public string[] Protocols { get; set; } = [];
    public FileAssociation[] FileAssociations { get; set; } = [];
    public AutostartDeclaration? Autostart { get; set; }
    public bool WindowsNotificationShortcut { get; set; }

    internal void ValidateWindows(WindowsDeployment options, string identifier)
    {
        if (WindowsNotificationShortcut && (!options.StartMenu || identifier.Length > 128))
            throw new InvalidDataException("Windows notification shortcuts require deployment.windows.startMenu and an application identifier of at most 128 characters.");
    }

    internal void Validate()
    {
        if (Protocols is null || Protocols.Length > 32 || Protocols.Any(scheme => string.IsNullOrEmpty(scheme) || scheme.Length > 64 || !char.IsAsciiLetterLower(scheme[0]) ||
            scheme.Any(c => !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c is not '+' and not '-' and not '.') ||
            scheme is "file" or "http" or "https" or "shell" or "data" or "javascript") || Protocols.Distinct(StringComparer.Ordinal).Count() != Protocols.Length)
            throw new InvalidDataException("Application protocols must be unique lowercase application-owned ASCII schemes, at most 32 declarations of 64 characters.");
        if (FileAssociations is null || FileAssociations.Length > 64) throw new InvalidDataException("Application fileAssociations must contain at most 64 declarations.");
        foreach (var association in FileAssociations)
            if (association is null || string.IsNullOrEmpty(association.Extension) || association.Extension.Length > 32 || association.Extension[0] != '.' || association.Extension.Skip(1).Any(c => !char.IsAsciiLetterOrDigit(c)) || association.Extension.Length < 2 ||
                association.Extension != association.Extension.ToLowerInvariant() ||
                string.IsNullOrEmpty(association.MimeType) || association.MimeType.Length > 128 || association.MimeType.Count(c => c == '/') != 1 ||
                association.MimeType.Split('/').Any(part => part.Length == 0 || part.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '+' or '.'))) ||
                association.Description is not null && (string.IsNullOrWhiteSpace(association.Description) || association.Description.Length > 200 || association.Description.Any(char.IsControl)))
                throw new InvalidDataException("File associations require a portable extension and MIME type.");
        if (FileAssociations.Select(association => association.Extension).Distinct(StringComparer.Ordinal).Count() != FileAssociations.Length)
            throw new InvalidDataException("Application file associations must have unique extensions.");
        if (Autostart is not null && (Autostart.Arguments is null || Autostart.Arguments.Length > 128 || Autostart.Arguments.Any(value => value is null || value.Length > 8192 || value.Any(char.IsControl))))
            throw new InvalidDataException("Autostart arguments must be at most 128 literal strings of at most 8192 characters without control characters.");
    }
}

public sealed class FileAssociation
{
    public string Extension { get; set; } = "";
    public string MimeType { get; set; } = "";
    public string? Description { get; set; }
}

public sealed class AutostartDeclaration { public string[] Arguments { get; set; } = []; }

public sealed class MacOSDeployment
{
    public string MinimumSystemVersion { get; set; } = "12.0";
    public string? SigningIdentity { get; set; }
    public string? Entitlements { get; set; }

    internal void Validate(string directory)
    {
        if (!Version.TryParse(MinimumSystemVersion, out var version) || version < new Version(12, 0))
            throw new InvalidDataException("deployment.macOS.minimumSystemVersion must be 12.0 or newer.");
        if (SigningIdentity is not null && (string.IsNullOrWhiteSpace(SigningIdentity) || SigningIdentity.Any(char.IsControl)))
            throw new InvalidDataException("The signing identity must be nonempty single-line text.");
        if (Entitlements is not null) ApplicationIdentity.RequireFile(directory, Entitlements);
    }
}
