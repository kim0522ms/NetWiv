using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace NetWiv.Desktop.Integration;

public static partial class RegistrationPlans
{
    /// <summary>Registers an already signed matching bundle with LaunchServices; never edits the bundle or default handlers.</summary>
    public static void RegisterMacBundle(DesktopAppIdentity identity, AppIntegrationDeclaration declaration, string bundlePath)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("LaunchServices bundle registration requires macOS.");
        ValidateMacBundle(identity, declaration, bundlePath);
        Run("/usr/bin/codesign", "--verify", "--strict", "--deep", bundlePath);
        var path = Encoding.UTF8.GetBytes(Path.GetFullPath(bundlePath));
        unsafe
        {
            fixed (byte* bytes = path)
            {
                var url = CFURLCreateFromFileSystemRepresentation(0, bytes, path.Length, 1);
                if (url == 0) throw new IOException("Could not create the application bundle URL.");
                try { if (LSRegisterURL(url, 1) != 0) throw new IOException("LaunchServices rejected the application bundle registration."); }
                finally { CFRelease(url); }
            }
        }
    }

    public static void ValidateMacBundle(DesktopAppIdentity identity, AppIntegrationDeclaration declaration, string bundlePath)
    {
        bundlePath = Path.GetFullPath(bundlePath);
        if (!bundlePath.EndsWith(".app", StringComparison.Ordinal) ||
            Path.GetDirectoryName(identity.ExecutablePath) != Path.Combine(bundlePath, "Contents", "MacOS") || !File.Exists(identity.ExecutablePath))
            throw new InvalidDataException("The installed executable must belong to the matching application bundle.");
        using var input = XmlReader.Create(Path.Combine(bundlePath, "Contents", "Info.plist"), new XmlReaderSettings
        { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, MaxCharactersInDocument = 1024 * 1024 });
        var dictionary = XDocument.Load(input).Root?.Element("dict") ?? throw new InvalidDataException("The bundle requires an XML Info.plist dictionary.");
        var values = Dictionary(dictionary);
        if (values.GetValueOrDefault("CFBundleIdentifier")?.Value != identity.Identifier ||
            values.GetValueOrDefault("CFBundleExecutable")?.Value != Path.GetFileName(identity.ExecutablePath))
            throw new InvalidDataException("Application bundle identity does not match the installed executable.");
        var schemes = values.GetValueOrDefault("CFBundleURLTypes")?.Elements("dict")
            .SelectMany(item => Dictionary(item).GetValueOrDefault("CFBundleURLSchemes")?.Elements("string").Select(element => element.Value) ?? [])
            .ToHashSet(StringComparer.Ordinal) ?? [];
        if (!schemes.SetEquals(declaration.Protocols)) throw new InvalidDataException("Application bundle protocols do not match the declarations.");
        var documentTypes = values.GetValueOrDefault("CFBundleDocumentTypes")?.Elements("dict").Select(Dictionary).ToArray() ?? [];
        var extensions = documentTypes.SelectMany(item => item.GetValueOrDefault("CFBundleTypeExtensions")?.Elements("string").Select(element => "." + element.Value) ?? []).ToHashSet(StringComparer.Ordinal);
        var mimes = documentTypes.SelectMany(item => item.GetValueOrDefault("CFBundleTypeMIMETypes")?.Elements("string").Select(element => element.Value) ?? []).ToHashSet(StringComparer.Ordinal);
        if (!extensions.SetEquals(declaration.FileAssociations.Select(item => item.Extension)) || !mimes.SetEquals(declaration.FileAssociations.Select(item => item.MimeType)))
            throw new InvalidDataException("Application bundle document types do not match the declarations.");
        foreach (var association in declaration.FileAssociations)
            if (!documentTypes.Any(item =>
                item.GetValueOrDefault("CFBundleTypeExtensions")?.Elements("string").Any(value => value.Value == association.Extension[1..]) == true &&
                item.GetValueOrDefault("CFBundleTypeMIMETypes")?.Elements("string").Any(value => value.Value == association.MimeType) == true))
                throw new InvalidDataException("Application bundle extension and MIME mappings do not match the declarations.");
    }

    private static Dictionary<string, XElement> Dictionary(XElement dictionary)
    {
        var elements = dictionary.Elements().ToArray();
        if (elements.Length % 2 != 0) throw new InvalidDataException("Invalid plist dictionary.");
        var result = new Dictionary<string, XElement>(StringComparer.Ordinal);
        for (var index = 0; index < elements.Length; index += 2)
            if (elements[index].Name != "key" || !result.TryAdd(elements[index].Value, elements[index + 1]))
                throw new InvalidDataException("Invalid or duplicate plist dictionary key.");
        return result;
    }

    [LibraryImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe partial nint CFURLCreateFromFileSystemRepresentation(nint allocator, byte* bytes, nint length, byte isDirectory);
    [LibraryImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial void CFRelease(nint value);
    [LibraryImport("/System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/LaunchServices")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int LSRegisterURL(nint url, byte update);
}
