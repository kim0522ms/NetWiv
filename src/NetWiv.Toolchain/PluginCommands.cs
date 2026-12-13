using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace NetWiv.Toolchain;

/// <summary>Installs literal static plugin references owned by the CLI. Application source and guest permissions are not edited.</summary>
public static partial class PluginCommands
{
    private const string GroupLabel = "NetWivPlugins";
    private const string NameMetadata = "NetWivPluginName", EntryMetadata = "NetWivPluginEntry";

    public static void Install(string directory, string name, string entryType, string? package, string? version, string? project)
    {
        ValidateName(name);
        ValidateEntry(entryType);
        if ((package is null) == (project is null)) throw new ArgumentException("Supply either --package or --project for a plugin.");
        if (package is not null && (!PackageId().IsMatch(package) || version is not null && !PackageVersion().IsMatch(version)))
            throw new ArgumentException("Package plugins require a literal package ID and, when supplied, a literal version.");
        if (project is not null && version is not null) throw new ArgumentException("--version applies only to package plugins.");
        var pluginProject = project is null ? null : Path.GetFullPath(project);
        if (pluginProject is not null && (!pluginProject.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || !File.Exists(pluginProject)))
            throw new ArgumentException("--project must name an existing plugin .csproj.");
        Mutate(directory, (document, root, group, ns, projectPath) =>
        {
            if (!HasSdk(root)) throw new InvalidDataException("Install NetWiv.Desktop.Sdk in the application before installing a plugin.");
            if (root.Descendants(ns + NameMetadata).Any(item => item.Value == name)) throw new InvalidDataException("The plugin name is already installed.");
            if (root.Descendants(ns + EntryMetadata).Any(item => item.Value == entryType)) throw new InvalidDataException("The plugin registration type is already installed.");
            var central = false;
            var addVersion = false;
            if (package is not null)
            {
                if (root.Descendants(ns + "PackageReference").Any(item => string.Equals((string?)item.Attribute("Include") ?? (string?)item.Attribute("Update"), package, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("The package already has an application reference; existing references are not adopted or overwritten.");
                (central, addVersion) = PackagePolicy(root, projectPath, package, version);
            }
            else
            {
                if (PathEquals(pluginProject!, projectPath)) throw new ArgumentException("An application cannot reference itself as a plugin.");
                foreach (var item in root.Descendants(ns + "ProjectReference"))
                {
                    var include = (string?)item.Attribute("Include");
                    if (include is null) continue;
                    var projectDirectory = Path.GetDirectoryName(projectPath)!;
                    include = include.Replace("$(MSBuildThisFileDirectory)", projectDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                        .Replace("$(MSBuildProjectDirectory)", projectDirectory, StringComparison.OrdinalIgnoreCase);
                    if (include.Contains("$(", StringComparison.Ordinal) || include.Contains("@(", StringComparison.Ordinal) || include.IndexOfAny(['*', '?', ';']) >= 0)
                        throw new NotSupportedException("Project plugin installation requires literal project references.");
                    var referenced = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(projectPath)!, Uri.UnescapeDataString(include)));
                    if (PathEquals(referenced, pluginProject!)) throw new InvalidDataException("The plugin project already has an application reference.");
                }
            }
            var newline = document.ToString(SaveOptions.DisableFormatting).Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            if (group is null)
            {
                group = new XElement(ns + "ItemGroup", new XAttribute("Label", GroupLabel));
                root.Add(new XText("  "), group, new XText(newline));
            }
            var reference = new XElement(ns + (package is null ? "ProjectReference" : "PackageReference"),
                new XAttribute("Include", package ?? ToolchainCli.EscapeMsBuild(Path.GetRelativePath(Path.GetDirectoryName(projectPath)!, pluginProject!).Replace('\\', '/'))));
            if (package is not null && !central) reference.Add(new XAttribute("Version", version!));
            if (addVersion)
                group.Add(new XText(newline + "    "), new XElement(ns + "PackageVersion",
                    new XAttribute("Include", package!), new XAttribute("Version", version!), new XAttribute("Label", name)));
            reference.Add(new XText(newline + "      "), new XElement(ns + NameMetadata, name),
                new XText(newline + "      "), new XElement(ns + EntryMetadata, entryType), new XText(newline + "    "));
            group.Add(new XText(newline + "    "), reference, new XText(newline + "  "));
        });
    }

    public static void Remove(string directory, string name)
    {
        ValidateName(name);
        Mutate(directory, (_, _, group, ns, _) =>
        {
            var entry = Owned(group, ns).SingleOrDefault(item => item.Name == name)
                ?? throw new InvalidDataException("The plugin name is not installed by this CLI.");
            group!.Elements(ns + "PackageVersion").SingleOrDefault(item => (string?)item.Attribute("Label") == name)?.Remove();
            entry.Element.Remove();
            if (group is not null && !group.Elements().Any() && !group.Nodes().OfType<XComment>().Any()) group.Remove();
        });
    }

    private sealed record OwnedReference(XElement Element, string Name, string Entry);
    private static OwnedReference[] Owned(XElement? group, XNamespace ns)
    {
        if (group is null) return [];
        if (group.Attributes().Any(attribute => attribute.Name != "Label")) throw new InvalidDataException("The CLI plugin group must be unconditional and unmodified.");
        var entries = new List<OwnedReference>();
        foreach (var item in group.Elements().Where(item => item.Name != ns + "PackageVersion"))
        {
            if (item.Name != ns + "PackageReference" && item.Name != ns + "ProjectReference"
                || item.Attributes().Any(attribute => attribute.Name != "Include" && (item.Name != ns + "PackageReference" || attribute.Name != "Version"))
                || string.IsNullOrEmpty((string?)item.Attribute("Include"))
                || item.Elements().Any(child => child.Name != ns + NameMetadata && child.Name != ns + EntryMetadata || child.HasAttributes || child.HasElements)
                || item.Elements(ns + NameMetadata).Count() != 1 || item.Elements(ns + EntryMetadata).Count() != 1)
                throw new InvalidDataException("The CLI plugin group contains an unrecognized or modified reference; integrate it explicitly.");
            if (item.Name == ns + "PackageReference" && (!PackageId().IsMatch((string)item.Attribute("Include")!)
                || item.Attribute("Version") is { } version && !PackageVersion().IsMatch(version.Value)))
                throw new InvalidDataException("CLI plugin package references require literal IDs and versions.");
            var name = item.Element(ns + NameMetadata)!.Value; var entry = item.Element(ns + EntryMetadata)!.Value;
            ValidateName(name); ValidateEntry(entry);
            if (entries.Any(existing => existing.Name == name || existing.Entry == entry)) throw new InvalidDataException("The CLI plugin group has duplicate names or registration types.");
            entries.Add(new(item, name, entry));
        }
        var versions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in group.Elements(ns + "PackageVersion"))
        {
            var id = (string?)item.Attribute("Include");
            if (id is null || !versions.Add(id) || item.Attributes().Count() != 3 || !item.IsEmpty ||
                !PackageVersion().IsMatch((string?)item.Attribute("Version") ?? "") ||
                !entries.Any(entry => entry.Name == (string?)item.Attribute("Label") && entry.Element.Name == ns + "PackageReference"
                    && (string?)entry.Element.Attribute("Include") == id && entry.Element.Attribute("Version") is null))
                throw new InvalidDataException("A CLI-owned package version is invalid or has no matching plugin.");
        }
        return entries.ToArray();
    }

    private static (bool Central, bool AddVersion) PackagePolicy(XElement project, string path, string package, string? version)
    {
        var props = Ancestors(Path.GetDirectoryName(path)!).Select(dir => Path.Combine(dir, "Directory.Packages.props")).FirstOrDefault(File.Exists);
        var documents = new List<XElement> { project };
        if (props is not null)
        {
            using var reader = XmlReader.Create(props, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            documents.Add(XElement.Load(reader));
        }
        var settings = documents.Select(root => root.Descendants(root.Name.Namespace + "ManagePackageVersionsCentrally").ToArray())
            .FirstOrDefault(items => items.Length != 0);
        var central = false;
        if (settings is not null)
        {
            if (settings.Length != 1 || settings[0].AncestorsAndSelf().Any(item => item.Attribute("Condition") is not null)
                || !bool.TryParse(settings[0].Value.Trim(), out central))
                throw new NotSupportedException("Conditional central package management requires an explicit application setting.");
        }
        if (central)
        {
            var existing = documents.SelectMany(root => root.Descendants(root.Name.Namespace + "PackageVersion"))
                .Where(item => string.Equals((string?)item.Attribute("Include") ?? (string?)item.Attribute("Update"), package, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (existing.Length != 0)
            {
                if (version is not null && existing.Any(item => ((string?)item.Attribute("Version") ?? (string?)item.Element(item.Name.Namespace + "Version")) != version))
                    throw new InvalidDataException("The requested version conflicts with central package settings. Omit --version to use the existing versions.");
                return (true, false);
            }
        }
        if (version is null) throw new ArgumentException("Supply --version for a package without an existing central version.");
        return (central, central);
    }

    private static void Mutate(string directory, Action<XDocument, XElement, XElement?, XNamespace, string> change)
    {
        var config = DesktopConfiguration.Load(directory);
        var path = DesktopConfiguration.ResolveChild(directory, config.Project);
        var mutexName = "NetWiv.Plugins." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path)));
        using var mutex = new Mutex(false, mutexName);
        try { if (!mutex.WaitOne(TimeSpan.FromSeconds(10))) throw new IOException("Another plugin operation owns this application project."); }
        catch (AbandonedMutexException) { }
        string? temporary = null;
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.ReadOnly)) != 0)
                throw new UnauthorizedAccessException("The application project must be a writable regular file.");
            var original = File.ReadAllBytes(path);
            if (original.Length > 1024 * 1024) throw new InvalidDataException("The application project exceeds the plugin editor's 1 MiB limit.");
            Encoding fileEncoding = original.AsSpan().StartsWith(Encoding.Unicode.Preamble) ? Encoding.Unicode :
                original.AsSpan().StartsWith(Encoding.BigEndianUnicode.Preamble) ? Encoding.BigEndianUnicode :
                new UTF8Encoding(original.AsSpan().StartsWith(Encoding.UTF8.Preamble));
            using var input = new MemoryStream(original);
            using var reader = XmlReader.Create(input, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            XDocument document;
            try { document = XDocument.Load(reader, LoadOptions.PreserveWhitespace); }
            catch (XmlException error) { throw new InvalidDataException("The application project must be well-formed XML without DTD declarations.", error); }
            var root = document.Root ?? throw new InvalidDataException("The application project is empty.");
            var ns = root.Name.Namespace;
            if (root.Name.LocalName != "Project" || root.Attribute("Sdk") is null)
                throw new InvalidDataException("Plugin installation requires an SDK-style application project.");
            if (document.Declaration?.Encoding is { } encoding && !encoding.Equals(fileEncoding.WebName, StringComparison.OrdinalIgnoreCase)
                && !(fileEncoding is UnicodeEncoding && encoding.Equals("utf-16", StringComparison.OrdinalIgnoreCase)))
                throw new NotSupportedException("The plugin editor supports UTF-8 or byte-order-marked UTF-16 project files.");
            var groups = root.Elements(ns + "ItemGroup").Where(item => (string?)item.Attribute("Label") == GroupLabel).ToArray();
            if (groups.Length > 1) throw new InvalidDataException("Only one CLI-owned plugin group is allowed.");
            var group = groups.SingleOrDefault();
            Owned(group, ns); // Validate ownership before either addition or removal.
            change(document, root, group, ns, path);
            temporary = Path.Combine(Path.GetDirectoryName(path)!, ".netwiv-plugin-" + Guid.NewGuid().ToString("N") + ".tmp");
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using (var writer = XmlWriter.Create(output, new XmlWriterSettings { Encoding = fileEncoding, Indent = false, NewLineHandling = NewLineHandling.None, OmitXmlDeclaration = document.Declaration is null, CloseOutput = false }))
                    document.Save(writer);
                output.Flush(true);
            }
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temporary, File.GetUnixFileMode(path));
            if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(original)) throw new IOException("The application project changed during plugin editing; no change was installed.");
            // One same-directory replacement publishes reference and registration metadata together.
            File.Replace(temporary, path, null);
            temporary = null;
        }
        finally { if (temporary is not null) File.Delete(temporary); mutex.ReleaseMutex(); }
    }

    private static bool HasSdk(XElement root) => root.Descendants().Any(item =>
        item.Name.LocalName == "PackageReference" && string.Equals((string?)item.Attribute("Include"), "NetWiv.Desktop.Sdk", StringComparison.OrdinalIgnoreCase)
        || item.Name.LocalName == "ProjectReference" && ((string?)item.Attribute("Include"))?.EndsWith("NetWiv.Desktop.Sdk.csproj", StringComparison.OrdinalIgnoreCase) == true
        || item.Name.LocalName == "Import" && ((string?)item.Attribute("Project"))?.Contains("NetWiv.Desktop.Sdk.targets", StringComparison.OrdinalIgnoreCase) == true);
    private static IEnumerable<string> Ancestors(string directory)
    { for (var current = new DirectoryInfo(directory); current is not null; current = current.Parent) yield return current.FullName; }
    private static bool PathEquals(string first, string second) => string.Equals(first, second, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    private static void ValidateName(string name)
    { if (name is null || !PluginName().IsMatch(name)) throw new ArgumentException("Plugin names must be 1 to 64 ASCII letters, digits, dots, underscores or dashes, starting with a letter."); }
    private static void ValidateEntry(string entry)
    { if (entry is null || !RegistrationType().IsMatch(entry)) throw new ArgumentException("--entry must name an accessible, fully qualified registration type with static Register(DesktopPluginRegistry)."); }
    [GeneratedRegex("^[A-Za-z][A-Za-z0-9_.-]{0,63}$", RegexOptions.CultureInvariant)] private static partial Regex PluginName();
    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*(?:\\.[A-Za-z_][A-Za-z0-9_]*)*$", RegexOptions.CultureInvariant)] private static partial Regex RegistrationType();
    [GeneratedRegex("^[A-Za-z0-9_][A-Za-z0-9_.-]{0,99}$", RegexOptions.CultureInvariant)] private static partial Regex PackageId();
    [GeneratedRegex("^[0-9]+\\.[0-9]+\\.[0-9]+(?:-[0-9A-Za-z.-]+)?(?:\\+[0-9A-Za-z.-]+)?$", RegexOptions.CultureInvariant)] private static partial Regex PackageVersion();
}
