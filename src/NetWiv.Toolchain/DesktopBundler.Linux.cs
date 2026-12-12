using System.Text;
using System.Xml.Linq;

namespace NetWiv.Toolchain;

public static partial class DesktopBundler
{
    private static async Task<string> BuildDebAsync(DesktopConfiguration config, string directory, string payload, string binary, string work, CancellationToken cancellation)
    {
        EnsureLinux();
        var package = LinuxName(config); var root = Path.Combine(work, "root");
        StageLinux(config, directory, payload, binary, root);
        var control = Path.Combine(root, "DEBIAN"); Directory.CreateDirectory(control);
        File.WriteAllText(Path.Combine(control, "control"), $"Package: {package}\nVersion: {Version(config)}\nArchitecture: amd64\nMaintainer: {Publisher(config)}\nDepends: libwebkit2gtk-4.1-0, libgtk-3-0, shared-mime-info, desktop-file-utils\nDescription: {config.Application.Description}\n");
        NormalizeUnix(root);
        var output = Path.Combine(work, package + "_" + Version(config) + "_amd64.deb");
        await Run(RequireTool("dpkg-deb"), ["--root-owner-group", "--build", root, output], work, cancellation).ConfigureAwait(false);
        return RequireArtifact(output);
    }

    private static async Task<string> BuildRpmAsync(DesktopConfiguration config, string directory, string payload, string binary, string work, CancellationToken cancellation)
    {
        EnsureLinux();
        var package = LinuxName(config); var top = Path.Combine(work, "rpmbuild");
        foreach (var part in new[] { "BUILD", "BUILDROOT", "RPMS", "SOURCES", "SPECS", "SRPMS" }) Directory.CreateDirectory(Path.Combine(top, part));
        var root = Path.Combine(top, "SOURCES", "root");
        StageLinux(config, directory, payload, binary, root); NormalizeUnix(root);
        var spec = Path.Combine(top, "SPECS", package + ".spec");
        File.WriteAllText(spec, RenderRpmSpec(config, root));
        await Run(RequireTool("rpmbuild"), ["-bb", "--define", "_topdir " + top, spec], work, cancellation).ConfigureAwait(false);
        var built = Directory.EnumerateFiles(Path.Combine(top, "RPMS"), "*.rpm", SearchOption.AllDirectories).SingleOrDefault()
            ?? throw new InvalidOperationException("rpmbuild did not produce one RPM artifact.");
        var output = Path.Combine(work, Path.GetFileName(built)); File.Move(built, output);
        return RequireArtifact(output);
    }

    internal static string RenderRpmSpec(DesktopConfiguration config, string sourceDirectory)
    {
        var package = LinuxName(config);
        var source = Shell(sourceDirectory).Replace("%", "%%", StringComparison.Ordinal);
        // Raw literal newlines follow the C# checkout; rpmbuild executes these sections with /bin/sh.
        return ($$"""
            Name: {{package}}
            Version: {{Version(config)}}
            Release: 1
            Summary: {{Rpm(config.Application.Description)}}
            License: {{Rpm(config.Deployment.License)}}
            BuildArch: x86_64
            Requires: webkit2gtk4.1, gtk3, shared-mime-info, desktop-file-utils
            %global debug_package %{nil}
            %define __os_install_post %{nil}
            %define _build_id_links none

            %description
            {{Rpm(config.Application.Description)}}

            %install
            mkdir -p "$RPM_BUILD_ROOT"
            cp -a {{source}}/. "$RPM_BUILD_ROOT/"

            %post
            /usr/bin/update-desktop-database /usr/share/applications || :
            {{(config.Application.Integration.FileAssociations.Length == 0 ? "" : "/usr/bin/update-mime-database /usr/share/mime || :")}}

            %postun
            /usr/bin/update-desktop-database /usr/share/applications || :
            {{(config.Application.Integration.FileAssociations.Length == 0 ? "" : "/usr/bin/update-mime-database /usr/share/mime || :")}}

            %files
            /usr/lib/{{package}}
            /usr/bin/{{package}}
            /usr/share/applications/{{package}}.desktop
            {{(config.Application.Integration.FileAssociations.Length == 0 ? "" : "/usr/share/mime/packages/" + package + ".xml")}}
            {{(config.Application.LinuxIcon is null ? "" : "/usr/share/icons/hicolor/" + (config.Application.LinuxIcon.EndsWith(".svg", StringComparison.OrdinalIgnoreCase) ? "scalable" : "256x256") + "/apps/" + package + Path.GetExtension(config.Application.LinuxIcon).ToLowerInvariant())}}
            """ + "\n").Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    private static async Task<string> BuildAppImageAsync(DesktopConfiguration config, string directory, string payload, string binary, string work, CancellationToken cancellation)
    {
        EnsureLinux();
        var package = LinuxName(config); var root = Path.Combine(work, package + ".AppDir");
        StageLinux(config, directory, payload, binary, root);
        WriteExecutable(Path.Combine(root, "AppRun"), "#!/bin/sh\nHERE=$(CDPATH= cd -- \"$(dirname -- \"$0\")\" && pwd) || exit 1\nexec \"$HERE/usr/lib/" + package + "/" + binary + "\" \"$@\"\n");
        File.Copy(Path.Combine(root, "usr", "share", "applications", package + ".desktop"), Path.Combine(root, package + ".desktop"));
        var icon = DesktopConfiguration.ResolveChild(directory, config.Application.LinuxIcon!);
        File.Copy(icon, Path.Combine(root, package + Path.GetExtension(icon).ToLowerInvariant()));
        NormalizeUnix(root);
        var runtime = DesktopConfiguration.ResolveChild(directory, config.Deployment.AppImageRuntime!);
        using (var input = File.OpenRead(runtime))
        {
            var header = new byte[20];
            if (input.Read(header) != header.Length || !header.Take(4).SequenceEqual(new byte[] { 0x7f, 0x45, 0x4c, 0x46 }) || header[4] != 2 || header[5] != 1 || header[18] != 62 || header[19] != 0)
                throw new InvalidDataException("The configured AppImage runtime must be an x86_64 ELF executable.");
        }
        var output = Path.Combine(work, package + "-" + Version(config) + "-x86_64.AppImage");
        await Run(RequireTool("appimagetool"), ["--runtime-file", runtime, root, output], work, cancellation).ConfigureAwait(false);
        return RequireArtifact(output);
    }

    private static void StageLinux(DesktopConfiguration config, string directory, string payload, string binary, string root)
    {
        EnsureLinux();
        var package = LinuxName(config); var app = Path.Combine(root, "usr", "lib", package);
        CopyTree(payload, app);
        var launcher = Path.Combine(root, "usr", "bin", package); Directory.CreateDirectory(Path.GetDirectoryName(launcher)!);
        WriteExecutable(launcher, "#!/bin/sh\nexec " + Shell("/usr/lib/" + package + "/" + binary) + " \"$@\"\n");
        var desktop = Path.Combine(root, "usr", "share", "applications"); Directory.CreateDirectory(desktop);
        File.WriteAllText(Path.Combine(desktop, package + ".desktop"), DesktopEntry(config));
        if (config.Application.Integration.FileAssociations.Length > 0)
        {
            var mime = Path.Combine(root, "usr", "share", "mime", "packages"); Directory.CreateDirectory(mime);
            SharedMimeInfo(config).Save(Path.Combine(mime, package + ".xml"));
        }
        if (config.Application.LinuxIcon is not null)
        {
            var extension = Path.GetExtension(config.Application.LinuxIcon).ToLowerInvariant();
            var icons = Path.Combine(root, "usr", "share", "icons", "hicolor", extension == ".svg" ? "scalable" : "256x256", "apps");
            Directory.CreateDirectory(icons);
            File.Copy(DesktopConfiguration.ResolveChild(directory, config.Application.LinuxIcon), Path.Combine(icons, package + extension));
        }
    }

    public static string DesktopEntry(DesktopConfiguration config)
    {
        var mime = config.Application.Integration.FileAssociations.Select(association => association.MimeType)
            .Concat(config.Application.Integration.Protocols.Select(protocol => "x-scheme-handler/" + protocol)).Distinct(StringComparer.Ordinal).ToArray();
        return "[Desktop Entry]\nType=Application\nName=" + DesktopValue(Product(config)) + "\nComment=" + DesktopValue(config.Application.Description) +
            "\nExec=" + LinuxName(config) + (mime.Length == 0 ? "" : " %U") + "\nIcon=" + LinuxName(config) + "\nTerminal=false\nCategories=Utility;\n" +
            (mime.Length == 0 ? "" : "MimeType=" + string.Join(';', mime) + ";\n");
    }

    public static XDocument SharedMimeInfo(DesktopConfiguration config)
    {
        XNamespace mime = "http://www.freedesktop.org/standards/shared-mime-info";
        return new XDocument(new XDeclaration("1.0", "utf-8", null), new XElement(mime + "mime-info",
            config.Application.Integration.FileAssociations.GroupBy(association => association.MimeType, StringComparer.Ordinal).Select(group =>
                new XElement(mime + "mime-type", new XAttribute("type", group.Key),
                    new XElement(mime + "comment", group.First().Description ?? config.Application.Name),
                    group.Select(association => new XElement(mime + "glob", new XAttribute("pattern", "*" + association.Extension)))))));
    }

    private static string LinuxName(DesktopConfiguration config) => config.Application.Identifier.ToLowerInvariant();
    private static string DesktopValue(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\t", "\\t", StringComparison.Ordinal);
    private static string Rpm(string value) => value.Replace("%", "%%", StringComparison.Ordinal);
    private static string Shell(string value) => "'" + value.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";
    private static void EnsureLinux() { if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Linux packages must be built on Linux."); }
    private static void WriteExecutable(string path, string contents)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        File.WriteAllText(path, contents, new UTF8Encoding(false));
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
    }
    private static void NormalizeUnix(string root)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        const UnixFileMode readable = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        const UnixFileMode executable = readable | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
        foreach (var directory in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories).Prepend(root)) File.SetUnixFileMode(directory, executable);
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            File.SetUnixFileMode(file, (File.GetUnixFileMode(file) & UnixFileMode.UserExecute) != 0 ? executable : readable);
    }
}
