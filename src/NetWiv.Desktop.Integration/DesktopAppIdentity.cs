using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace NetWiv.Desktop.Integration;

public sealed class DesktopAppIdentity
{
    public DesktopAppIdentity(string identifier, string displayName, string executablePath, IEnumerable<string>? fixedArguments = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identifier);
        if (identifier.Length is < 3 or > 200 || identifier.Split('.').Length < 2 ||
            identifier.Split('.').Any(part => part.Length == 0 || !char.IsAsciiLetter(part[0]) || part.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')))
            throw new ArgumentException("Application identifier must be an ASCII reverse-DNS identifier.", nameof(identifier));
        ValidateText(displayName, nameof(displayName), 200);
        ValidateText(executablePath, nameof(executablePath), 4096);
        if (!Path.IsPathFullyQualified(executablePath)) throw new ArgumentException("Executable path must be absolute.", nameof(executablePath));
        var arguments = fixedArguments?.ToArray() ?? [];
        if (arguments.Length > 128) throw new ArgumentException("Too many fixed arguments.", nameof(fixedArguments));
        foreach (var argument in arguments) ValidateText(argument, nameof(fixedArguments), 8192, allowEmpty: true);
        if (arguments.Sum(Encoding.UTF8.GetByteCount) > 16 * 1024) throw new ArgumentException("Fixed arguments exceed the launch size limit.", nameof(fixedArguments));
        Identifier = identifier; DisplayName = displayName; ExecutablePath = Path.GetFullPath(executablePath);
        FixedArguments = Array.AsReadOnly(arguments);
        var material = identifier + "\0" + ExecutablePath + "\0" + string.Join('\0', arguments);
        Owner = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material)));
    }

    public string Identifier { get; }
    public string DisplayName { get; }
    public string ExecutablePath { get; }
    public IReadOnlyList<string> FixedArguments { get; }
    /// <summary>Stable ownership token for this identity, installed executable and fixed launch arguments.</summary>
    public string Owner { get; }

    public ProcessStartInfo CreateStartInfo(IEnumerable<string> activationArguments)
    {
        var result = new ProcessStartInfo(ExecutablePath) { UseShellExecute = false };
        foreach (var argument in FixedArguments.Concat(activationArguments))
        { ValidateText(argument, nameof(activationArguments), 8192, allowEmpty: true); result.ArgumentList.Add(argument); }
        return result;
    }

    internal static void ValidateText(string value, string name, int maximum, bool allowEmpty = false)
    {
        ArgumentNullException.ThrowIfNull(value, name);
        if ((!allowEmpty && string.IsNullOrWhiteSpace(value)) || value.Length > maximum || value.Any(char.IsControl))
            throw new ArgumentException("Value is empty, too long, or contains control characters.", name);
    }
}

public sealed record FileAssociation(string Extension, string MimeType, string? Description = null);

public sealed class AppIntegrationDeclaration
{
    public AppIntegrationDeclaration(IEnumerable<string>? protocols = null, IEnumerable<FileAssociation>? fileAssociations = null,
        IEnumerable<string>? autostartArguments = null)
    {
        var schemes = protocols?.ToArray() ?? [];
        var files = fileAssociations?.ToArray() ?? [];
        var startup = autostartArguments?.ToArray();
        if (schemes.Length > 32 || files.Length > 64 || startup?.Length > 128) throw new ArgumentException("Too many integration declarations.");
        foreach (var scheme in schemes)
            if (scheme.Length is < 1 or > 64 || !char.IsAsciiLetter(scheme[0]) ||
                scheme.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '+' or '-' or '.')) || scheme != scheme.ToLowerInvariant() ||
                scheme is "file" or "http" or "https" or "shell" or "data" or "javascript")
                throw new ArgumentException("Protocols must be lower-case application-owned URI schemes.");
        foreach (var file in files)
        {
            if (file.Extension.Length is < 2 or > 32 || file.Extension[0] != '.' || file.Extension[1..].Any(c => !char.IsAsciiLetterOrDigit(c)) ||
                file.Extension != file.Extension.ToLowerInvariant() || file.MimeType.Length > 128 || file.MimeType.Count(c => c == '/') != 1 ||
                file.MimeType.Split('/').Any(part => part.Length == 0 || part.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '+' or '.'))))
                throw new ArgumentException("Invalid extension or MIME type declaration.");
            if (file.Description is not null) DesktopAppIdentity.ValidateText(file.Description, nameof(fileAssociations), 200);
        }
        if (schemes.Distinct(StringComparer.Ordinal).Count() != schemes.Length || files.Select(x => x.Extension).Distinct(StringComparer.Ordinal).Count() != files.Length)
            throw new ArgumentException("Duplicate integration declaration.");
        if (startup is not null) foreach (var argument in startup) DesktopAppIdentity.ValidateText(argument, nameof(autostartArguments), 8192, true);
        Protocols = Array.AsReadOnly(schemes); FileAssociations = Array.AsReadOnly(files);
        AutostartArguments = startup is null ? null : Array.AsReadOnly(startup);
    }

    public IReadOnlyList<string> Protocols { get; }
    public IReadOnlyList<FileAssociation> FileAssociations { get; }
    public IReadOnlyList<string>? AutostartArguments { get; }
    /// <summary>Include an owned Windows Start menu shortcut carrying this application's notification AUMID. Apply the combined registration plan explicitly.</summary>
    public bool WindowsNotificationShortcut { get; init; }
}

public sealed record ActivationTargets(IReadOnlyList<Uri> Protocols, IReadOnlyList<string> Files,
    IReadOnlyList<Uri> OrderedTargets);

public static class ActivationParser
{
    /// <summary>Consumes arguments after argv[0]; never executes them. Unknown switches and targets are rejected.</summary>
    public static ActivationTargets Parse(AppIntegrationDeclaration declaration, IReadOnlyList<string> arguments, string workingDirectory)
    {
        if (arguments.Count > 128 || !Path.IsPathFullyQualified(workingDirectory)) throw new ArgumentException("Invalid activation arguments.");
        List<Uri> urls = []; List<string> files = []; List<Uri> ordered = [];
        foreach (var argument in arguments)
        {
            DesktopAppIdentity.ValidateText(argument, nameof(arguments), 8192);
            if (Uri.TryCreate(argument, UriKind.Absolute, out var uri) && !uri.IsFile)
            {
                if (!declaration.Protocols.Contains(uri.Scheme, StringComparer.Ordinal)) throw new ArgumentException("Undeclared protocol activation.");
                urls.Add(uri); ordered.Add(uri); continue;
            }
            if (argument.StartsWith('-')) throw new ArgumentException("Switches are not open targets.");
            var path = uri?.IsFile == true ? uri.LocalPath : Path.GetFullPath(argument, workingDirectory);
            if (!declaration.FileAssociations.Any(x => string.Equals(x.Extension, Path.GetExtension(path), StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("Undeclared file activation.");
            files.Add(path); ordered.Add(new Uri(path));
        }
        return new(urls.AsReadOnly(), files.AsReadOnly(), ordered.AsReadOnly());
    }
}
