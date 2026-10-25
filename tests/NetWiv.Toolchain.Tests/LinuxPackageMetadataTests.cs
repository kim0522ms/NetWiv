using System.Diagnostics;
using System.Text.Json;
using System.Xml.Linq;
using NetWiv.Toolchain;

internal static class LinuxPackageMetadataTests
{
    internal static int RunPortableChecks()
    {
        var config = new DesktopConfiguration
        {
            Application = new()
            {
                Identifier = "com.netwiv.lineending", Version = "2.3.4", Description = "Literal 100% fixture",
                Integration = new() { FileAssociations = [new() { Extension = ".nwfixture", MimeType = "application/x-netwiv-fixture" }] }
            }
        };
        var spec = DesktopBundler.RenderRpmSpec(config, "/owned input/O'Brien 100%");
        Require(!spec.Contains('\r') && spec.EndsWith('\n'), "RPM spec uses LF even when C# raw literals were compiled from a CRLF checkout");
        Require(spec.Contains("Summary: Literal 100%% fixture\n", StringComparison.Ordinal), "RPM macro literals remain escaped");
        Require(spec.Contains("%install\nmkdir -p \"$RPM_BUILD_ROOT\"\ncp -a '/owned input/O'\"'\"'Brien 100%%'/. \"$RPM_BUILD_ROOT/\"\n", StringComparison.Ordinal), "RPM install script preserves shell argument boundaries with Unix newlines");
        Require(spec.Contains("%post\n/usr/bin/update-desktop-database /usr/share/applications || :\n/usr/bin/update-mime-database /usr/share/mime || :\n", StringComparison.Ordinal) &&
            spec.Contains("%postun\n/usr/bin/update-desktop-database /usr/share/applications || :\n/usr/bin/update-mime-database /usr/share/mime || :\n", StringComparison.Ordinal), "RPM metadata scripts use Unix newlines");
        Console.WriteLine("PASS: RPM spec shell sections use LF and preserve quoted paths and literal percent signs");
        return 1;
    }

    internal static async Task RunAsync(string directory, string appImageRuntime)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Linux package metadata requires Linux packaging tools.");
        var application = Path.Combine(directory, "Linux metadata fixture"); Directory.CreateDirectory(application);
        var payload = Path.Combine(directory, "metadata payload"); Directory.CreateDirectory(payload);
        const string binary = "Fixture";
        // Give AppImage an actual ELF architecture; this copied .NET test host is never launched.
        File.Copy(Environment.ProcessPath ?? throw new InvalidOperationException("The .NET test host path is unavailable."), Path.Combine(payload, binary));
        File.SetUnixFileMode(Path.Combine(payload, binary), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        DeploymentPayload.Write(payload, "linux-x64", "none");
        var identity = "com.netwiv.metadata.run" + Guid.NewGuid().ToString("N");
        File.WriteAllText(Path.Combine(application, "App.csproj"), "<Project/>");
        File.WriteAllText(Path.Combine(application, "icon.svg"), "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"256\" height=\"256\"><rect width=\"256\" height=\"256\" fill=\"#224488\"/></svg>");
        File.Copy(Path.GetFullPath(appImageRuntime), Path.Combine(application, "appimage-runtime"));
        File.WriteAllText(Path.Combine(application, "netwiv.conf.json"), JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            application = new { identifier = identity, name = "Metadata & URL fixture", description = "Literal 100% package metadata", version = "2.3.4", executableName = binary, linuxIcon = "icon.svg",
                integration = new { protocols = new[] { "netwiv-metadata" }, fileAssociations = new[] { new { extension = ".nwmetadata", mimeType = "application/x-netwiv-metadata", description = "Files & metadata" } } } },
            deployment = new { appImageRuntime = "appimage-runtime", license = "MIT" }
        }));
        var artifacts = await DesktopBundler.BundlePublishedAsync(application, "linux-x64", payload, Path.Combine(application, "bundles"), "deb,rpm,appimage", noSign: true);
        Require(artifacts.Length == 3 && artifacts.Select(path => Path.GetExtension(path).ToLowerInvariant()).ToHashSet(StringComparer.Ordinal)
            .SetEquals(new[] { ".deb", ".rpm", ".appimage" }), "exactly one DEB, RPM and AppImage artifact is required");
        foreach (var artifact in artifacts)
        {
            var format = Path.GetExtension(artifact).ToLowerInvariant();
            var root = Path.Combine(application, "extracted-" + format[1..]); Directory.CreateDirectory(root);
            if (format == ".deb")
            {
                await Capture("dpkg-deb", ["--extract", artifact, root], application);
                await VerifyAsync(artifact, root, application);
            }
            else if (format == ".rpm")
            {
                await Capture("rpm", ["--root", root, "--dbpath", "/var/lib/rpm", "--initdb"], application);
                var installed = false;
                try
                {
                    await Capture("rpm", ["--root", root, "--dbpath", "/var/lib/rpm", "--nodeps", "--noscripts", "--notriggers", "--install", artifact], application);
                    installed = true;
                    await VerifyAsync(artifact, root, application);
                }
                finally { if (installed) await Capture("rpm", ["--root", root, "--dbpath", "/var/lib/rpm", "--nodeps", "--noscripts", "--notriggers", "--erase", identity], application); }
            }
            else if (format == ".appimage")
            {
                await Capture(artifact, ["--appimage-extract"], root);
                await VerifyAsync(artifact, Path.Combine(root, "squashfs-root"), application);
            }
            else throw new InvalidOperationException("Unexpected Linux package metadata format: " + format);
            Console.WriteLine("PASS: " + format[1..] + " actual desktop/icon/URL/MIME metadata" +
                (format == ".appimage" ? " (no distribution dependency header)" : " and declared dependency headers") + " (no application launch)");
        }
        Console.WriteLine("PASS 3: Linux package metadata (no GUI or dependency-resolution acceptance)");
    }

    internal static async Task VerifyAsync(string artifact, string root, string application)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var config = DesktopConfiguration.Load(application);
        var identity = config.Application.Identifier.ToLowerInvariant();
        var desktop = Path.Combine(root, "usr", "share", "applications", identity + ".desktop");
        await Capture("desktop-file-validate", [desktop], application);
        var entries = File.ReadAllLines(desktop).Where(line => line.Contains('=')).Select(line => line.Split('=', 2)).ToDictionary(parts => parts[0], parts => parts[1], StringComparer.Ordinal);
        var expectedMime = config.Application.Integration.FileAssociations.Select(value => value.MimeType)
            .Concat(config.Application.Integration.Protocols.Select(value => "x-scheme-handler/" + value)).ToHashSet(StringComparer.Ordinal);
        Require(entries["Type"] == "Application" && entries["Name"] == config.Application.Name && entries["Comment"] == config.Application.Description && entries["Terminal"] == "false", "desktop display metadata");
        Require(entries["Exec"] == identity + (expectedMime.Count == 0 ? "" : " %U") && entries["Icon"] == identity, "desktop executable/URL argument and icon identity");
        Require((entries.TryGetValue("MimeType", out var mime) ? mime.Split(';', StringSplitOptions.RemoveEmptyEntries) : []).ToHashSet(StringComparer.Ordinal).SetEquals(expectedMime), "exact file and URL handler declarations");
        var launcher = Path.Combine(root, "usr", "bin", identity);
        Require(File.Exists(Path.Combine(root, "usr", "lib", identity, config.Application.ExecutableName)) &&
            (File.GetUnixFileMode(launcher) & UnixFileMode.UserExecute) != 0, "desktop launcher resolves to an executable package-owned path");
        Require(File.ReadAllText(launcher) == "#!/bin/sh\nexec '/usr/lib/" + identity + "/" + config.Application.ExecutableName + "' \"$@\"\n", "desktop launcher executes the declared payload and preserves all URL/file arguments");
        await Capture("/bin/sh", ["-n", launcher], application);
        if (Path.GetExtension(artifact).Equals(".AppImage", StringComparison.OrdinalIgnoreCase))
        {
            var appRun = Path.Combine(root, "AppRun");
            Require((File.GetUnixFileMode(appRun) & UnixFileMode.UserExecute) != 0 && File.ReadAllText(appRun) ==
                "#!/bin/sh\nHERE=$(CDPATH= cd -- \"$(dirname -- \"$0\")\" && pwd) || exit 1\nexec \"$HERE/usr/lib/" + identity + "/" + config.Application.ExecutableName + "\" \"$@\"\n", "AppRun resolves its own directory, executes the extracted payload and forwards arguments");
            await Capture("/bin/sh", ["-n", appRun], application);
        }
        if (config.Application.LinuxIcon is { } icon)
        {
            var extension = Path.GetExtension(icon).ToLowerInvariant();
            var packaged = Path.Combine(root, "usr", "share", "icons", "hicolor", extension == ".svg" ? "scalable" : "256x256", "apps", identity + extension);
            Require(File.ReadAllBytes(packaged).SequenceEqual(File.ReadAllBytes(DesktopConfiguration.ResolveChild(application, icon))), "hicolor icon path and exact configured bytes");
            if (Path.GetExtension(artifact).Equals(".AppImage", StringComparison.OrdinalIgnoreCase))
            {
                Require(File.ReadAllBytes(Path.Combine(root, identity + extension)).SequenceEqual(File.ReadAllBytes(packaged)), "AppImage root icon resolves its desktop Icon key");
                Require(File.ReadAllBytes(Path.Combine(root, identity + ".desktop")).SequenceEqual(File.ReadAllBytes(desktop)), "AppImage root desktop metadata");
            }
        }
        if (config.Application.Integration.FileAssociations.Length > 0)
        {
            XNamespace ns = "http://www.freedesktop.org/standards/shared-mime-info";
            var document = XDocument.Load(Path.Combine(root, "usr", "share", "mime", "packages", identity + ".xml"));
            foreach (var group in config.Application.Integration.FileAssociations.GroupBy(value => value.MimeType, StringComparer.Ordinal))
            {
                var type = document.Root!.Elements(ns + "mime-type").Single(element => element.Attribute("type")?.Value == group.Key);
                foreach (var association in group)
                    Require(type.Elements(ns + "glob").Any(element => element.Attribute("pattern")?.Value == "*" + association.Extension), "custom MIME extension mapping");
                Require(type.Element(ns + "comment")?.Value == (group.First().Description ?? config.Application.Name), "escaped MIME description");
            }
        }
        await Capture("update-desktop-database", [Path.GetDirectoryName(desktop)!], application);
        var cache = File.ReadAllText(Path.Combine(Path.GetDirectoryName(desktop)!, "mimeinfo.cache"));
        foreach (var type in expectedMime) Require(cache.Contains(type + "=" + identity + ".desktop;", StringComparison.Ordinal), "private desktop cache indexes declared handler " + type);
        var format = Path.GetExtension(artifact).ToLowerInvariant();
        if (format == ".deb")
        {
            foreach (var (field, value) in new[] { ("Package", identity), ("Version", config.Application.Version), ("Architecture", "amd64"), ("Description", config.Application.Description) })
                Require((await Capture("dpkg-deb", ["--field", artifact, field], application)).Trim() == value, "actual DEB " + field);
            var dependencies = (await Capture("dpkg-deb", ["--field", artifact, "Depends"], application)).Split(',').Select(value => value.Trim()).ToHashSet(StringComparer.Ordinal);
            Require(new[] { "libwebkit2gtk-4.1-0", "libgtk-3-0", "shared-mime-info", "desktop-file-utils" }.All(dependencies.Contains), "DEB declares existing WebKit/GTK and metadata-tool requirements");
        }
        else if (format == ".rpm")
        {
            var fields = (await Capture("rpm", ["--query", "--package", "--queryformat", "%{NAME}\\n%{VERSION}\\n%{ARCH}\\n%{LICENSE}\\n%{SUMMARY}\\n", artifact], application)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Require(fields.SequenceEqual(new[] { identity, config.Application.Version, "x86_64", config.Deployment.License, config.Application.Description }), "actual RPM identity/version/architecture/license/summary");
            var dependencies = (await Capture("rpm", ["--query", "--package", "--requires", artifact], application)).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(value => value.Split(' ', 2)[0]).ToHashSet(StringComparer.Ordinal);
            Require(new[] { "webkit2gtk4.1", "gtk3", "shared-mime-info", "desktop-file-utils" }.All(dependencies.Contains), "RPM declares existing WebKit/GTK and metadata-tool requirements");
        }
        // AppImage has no DEB/RPM dependency header; metadata checks do not prove clean-OS runtime availability.
    }

    private static async Task<string> Capture(string executable, string[] arguments, string directory)
    {
        var info = new ProcessStartInfo(executable) { WorkingDirectory = directory, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Cannot start package metadata tool.");
        var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch { if (!process.HasExited) process.Kill(entireProcessTree: true); throw; }
        var text = await output; await error;
        Require(process.ExitCode == 0, Path.GetFileName(executable) + " metadata command failed: " + process.ExitCode);
        return text;
    }
    private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
}
