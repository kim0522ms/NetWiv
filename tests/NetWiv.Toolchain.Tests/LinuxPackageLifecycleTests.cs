using System.Text.Json.Nodes;
using NetWiv.Toolchain;

internal static class LinuxPackageLifecycleTests
{
    internal static void Prepare(string application)
    {
        var path = Path.Combine(application, "Program.cs");
        var source = File.ReadAllText(path);
        const string receipt = "receipt != \"Hello World\"";
        const string probe = "internal static class PackageProbe\n{";
        const string main = "private static void Main()\n    {";
        if (!source.Contains(receipt, StringComparison.Ordinal) || !source.Contains(probe, StringComparison.Ordinal) || !source.Contains(main, StringComparison.Ordinal))
            throw new InvalidOperationException("The desktop fixture changed; update the Linux lifecycle probe.");
        source = source.Replace(receipt, "receipt != \"Hello World:\" + (Environment.GetCommandLineArgs().Length == 3 ? Environment.GetCommandLineArgs()[1] : \"\")", StringComparison.Ordinal)
            .Replace(main, main + "\n        var arguments = Environment.GetCommandLineArgs();\n        if (arguments.Length > 1 && (arguments.Length != 3 || arguments[2] is not (\"managed\" or \"aot\") || System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported != (arguments[2] == \"managed\"))) throw new InvalidOperationException(\"Unexpected installed runtime mode.\");", StringComparison.Ordinal)
            .Replace("builder.Permissions.AllowLocal(\"package.ack\");", "builder.Permissions.AllowLocal(\"package.ack\");\n        builder.Permissions.AllowLocal(\"package.state\");", StringComparison.Ordinal)
            .Replace(probe, probe + "\n    [DesktopEndpoint(\"package.state\")]\n    public static string State(string request) { var path = Path.Combine(AppContext.BaseDirectory, \"resources\", \"lifecycle-state.txt\"); return File.Exists(path) ? File.ReadAllText(path) : \"\"; }", StringComparison.Ordinal);
        File.WriteAllText(path, source);
        var script = Path.Combine(application, "wwwroot", "app.js");
        var javascript = File.ReadAllText(script);
        const string acknowledge = "await client.invoke(defineEndpoint('package.ack'), result);";
        if (!javascript.Contains(acknowledge, StringComparison.Ordinal)) throw new InvalidOperationException("The desktop acknowledgement script changed.");
        File.WriteAllText(script, javascript.Replace(acknowledge,
            "const state = await client.invoke(defineEndpoint('package.state'), '');\n  await client.invoke(defineEndpoint('package.ack'), result + ':' + state);", StringComparison.Ordinal));
    }

    internal static async Task RunAsync(string application, string payload, string mode)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Linux lifecycle requires Linux package tools.");
        Require(mode is "managed" or "aot", "known publish mode");
        var configurationPath = Path.Combine(application, "netwiv.conf.json");
        var original = File.ReadAllText(configurationPath);
        var configuration = JsonNode.Parse(original)!.AsObject();
        var resources = configuration["deployment"]!["resources"]!.AsArray().Select(item => item!.GetValue<string>()).ToArray();
        var identity = configuration["application"]!["identifier"]!.GetValue<string>().ToLowerInvariant();
        var binary = configuration["application"]!["executableName"]!.GetValue<string>();
        var work = Path.Combine(application, "lifecycle-" + mode); Directory.CreateDirectory(work);
        var published = AssetPipeline.Inspect(payload).Assets.Where(entry => !entry.Key.StartsWith("resources/", StringComparison.Ordinal)).ToArray();
        var installedFiles = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            Configure("2.3.4");
            var older = await DesktopBundler.BundlePublishedAsync(application, "linux-x64", payload, Path.Combine(work, "older"), "deb,rpm,appimage", noSign: true);
            Configure("2.3.5");
            var newer = await DesktopBundler.BundlePublishedAsync(application, "linux-x64", payload, Path.Combine(work, "newer"), "deb,rpm,appimage", noSign: true);
            foreach (var artifacts in new[] { older, newer })
                Require(artifacts.Length == 3 && artifacts.Select(path => Path.GetExtension(path).ToLowerInvariant()).ToHashSet(StringComparer.Ordinal)
                    .SetEquals(new[] { ".deb", ".rpm", ".appimage" }), "exact three-format version artifacts");
            foreach (var format in new[] { ".deb", ".rpm", ".appimage" })
            {
                var oldArtifact = older.Single(path => Path.GetExtension(path).Equals(format, StringComparison.OrdinalIgnoreCase));
                var newArtifact = newer.Single(path => Path.GetExtension(path).Equals(format, StringComparison.OrdinalIgnoreCase));
                var root = Path.Combine(work, format[1..]); Directory.CreateDirectory(root);
                if (format == ".appimage") await VerifyAppImage(root, oldArtifact, newArtifact);
                else await VerifyPackage(root, format, oldArtifact, newArtifact);
            }
        }
        finally { File.WriteAllText(configurationPath, original); }

        void Configure(string version)
        {
            configuration["application"]!["version"] = version;
            File.WriteAllText(Path.Combine(application, "lifecycle-state.txt"), version);
            var extra = version == "2.3.4" ? "lifecycle-retired.txt" : "lifecycle-introduced.txt";
            File.WriteAllText(Path.Combine(application, extra), "owned " + version);
            configuration["deployment"]!["resources"] = new JsonArray(resources.Concat(new[] { "lifecycle-state.txt", extra }).Select(value => JsonValue.Create(value)).ToArray());
            File.WriteAllText(configurationPath, configuration.ToJsonString());
        }

        async Task VerifyState(string root, string artifact, string version, string sentinel, bool appImage)
        {
            Configure(version);
            var config = DesktopConfiguration.Load(application);
            var expectedRoot = Path.Combine(work, "expected-" + version);
            DeploymentResources.Stage(application, config.Deployment.Resources, expectedRoot);
            var expected = published.Concat(AssetPipeline.Inspect(expectedRoot).Assets).ToArray();
            var packaged = Path.Combine(root, "usr", "lib", identity);
            var actual = AssetPipeline.Inspect(packaged).Assets.ToDictionary(entry => entry.Key, StringComparer.Ordinal);
            foreach (var entry in expected)
            {
                Require(actual.TryGetValue(entry.Key, out var file) && file.Sha256 == entry.Sha256, "installed payload bytes: " + entry.Key);
                installedFiles.Add(entry.Key);
            }
            Require(!File.Exists(Path.Combine(packaged, "resources", version == "2.3.4" ? "lifecycle-introduced.txt" : "lifecycle-retired.txt")), "obsolete version resource absent");
            Require(File.ReadAllText(sentinel) == "preserve", "unrelated user file survives replacement/recovery");
            Require(File.Exists(Path.Combine(packaged, binary + ".dll")) == (mode == "managed") &&
                File.Exists(Path.Combine(packaged, "libcoreclr.so")) == (mode == "managed"), "installed runtime closure shape");
            Require(DeploymentPayload.Validate(packaged, "linux-x64").Backend == "linux", "actual desktop deployment payload");
            await LinuxPackageMetadataTests.VerifyAsync(artifact, root, application);
            await Run(appImage ? Path.Combine(root, "AppRun") : Path.Combine(packaged, binary), [version, mode], root);
        }

        async Task VerifyPackage(string root, string format, string older, string newer)
        {
            Require(Path.IsPathFullyQualified(root) && Path.GetDirectoryName(root) == work && Path.GetFileName(root) == format[1..], "isolated package root boundary");
            var packaged = Path.Combine(root, "usr", "lib", identity); Directory.CreateDirectory(packaged);
            var sentinel = Path.Combine(packaged, "unrelated-user-file.txt"); File.WriteAllText(sentinel, "preserve");
            var installed = false;
            if (format == ".rpm") await Run("rpm", ["--root", root, "--dbpath", "/var/lib/rpm", "--initdb"], application);
            try
            {
                await Install(older, false); installed = true;
                await VerifyVersion("2.3.4");
                await VerifyState(root, older, "2.3.4", sentinel, false);
                await Install(newer, false);
                await VerifyVersion("2.3.5");
                await VerifyState(root, newer, "2.3.5", sentinel, false);
                File.Delete(Path.Combine(packaged, "resources", "lifecycle-state.txt"));
                await Install(newer, true);
                await VerifyVersion("2.3.5");
                await VerifyState(root, newer, "2.3.5", sentinel, false);
            }
            finally
            {
                if (installed)
                    await Run(format == ".deb" ? "dpkg" : "rpm", format == ".deb"
                        ? ["--root", root, "--force-not-root", "--remove", identity]
                        : ["--root", root, "--dbpath", "/var/lib/rpm", "--nodeps", "--noscripts", "--notriggers", "--erase", identity], application);
            }
            foreach (var file in installedFiles) Require(!File.Exists(DesktopConfiguration.ResolveChild(packaged, file)), "all owned package files removed: " + file);
            Require(File.ReadAllText(sentinel) == "preserve", "uninstall preserves unrelated user file");
            if (format == ".deb") Require(!File.ReadAllText(Path.Combine(root, "var", "lib", "dpkg", "status")).Contains("Status: install ok installed", StringComparison.Ordinal), "isolated DEB registration removed");
            else await Run("rpm", ["--root", root, "--dbpath", "/var/lib/rpm", "--query", identity], application, 1);
            foreach (var file in new[] { "usr/bin/" + identity, "usr/share/applications/" + identity + ".desktop", "usr/share/mime/packages/" + identity + ".xml", "usr/share/icons/hicolor/scalable/apps/" + identity + ".svg" })
                Require(!File.Exists(DesktopConfiguration.ResolveChild(root, file)), "owned integration removed: " + file);
            await Run("update-desktop-database", [Path.Combine(root, "usr", "share", "applications")], application);
            Require(!File.ReadAllText(Path.Combine(root, "usr", "share", "applications", "mimeinfo.cache")).Contains(identity, StringComparison.Ordinal), "private handler cache cleared");
            Console.WriteLine("PASS: " + mode + " " + format[1..] + " isolated upgrade, reinstall recovery, native resource IPC and owned removal");

            Task Install(string artifact, bool reinstall) => Run(format == ".deb" ? "dpkg" : "rpm", format == ".deb"
                ? ["--root", root, "--force-not-root", "--force-depends", "--install", artifact]
                : ["--root", root, "--dbpath", "/var/lib/rpm", "--nodeps", "--noscripts", "--notriggers", "--upgrade", .. (reinstall ? new[] { "--replacepkgs" } : []), artifact], application);
            async Task VerifyVersion(string version)
            {
                if (format == ".rpm") await Run("rpm", ["--root", root, "--dbpath", "/var/lib/rpm", "--query", identity + "-" + version + "-1.x86_64"], application);
                else
                {
                    var status = File.ReadAllLines(Path.Combine(root, "var", "lib", "dpkg", "status"));
                    Require(status.Contains("Package: " + identity) && status.Contains("Version: " + version) && status.Contains("Status: install ok installed"), "isolated DEB installed version");
                }
            }
        }

        async Task VerifyAppImage(string root, string older, string newer)
        {
            var image = Path.Combine(root, "installed.AppImage");
            var extracted = Path.Combine(root, "squashfs-root");
            var sentinel = Path.Combine(root, "unrelated-user-file.txt"); File.WriteAllText(sentinel, "preserve");
            try
            {
                await Replace(older, "2.3.4");
                await Replace(newer, "2.3.5");
                File.Delete(Path.Combine(extracted, "usr", "lib", identity, "resources", "lifecycle-state.txt"));
                await Extract();
                await VerifyState(extracted, newer, "2.3.5", sentinel, true);
            }
            finally
            {
                DeleteExtraction();
                File.Delete(image);
            }
            Require(!File.Exists(image) && !Directory.Exists(extracted) && File.ReadAllText(sentinel) == "preserve", "owned AppImage/extraction removal preserves adjacent user data");
            Console.WriteLine("PASS: " + mode + " AppImage user-owned copy/replace/re-extract recovery and native IPC (no OS installer)");

            async Task Replace(string artifact, string version)
            {
                var replacement = Path.Combine(root, "replacement.AppImage"); File.Copy(artifact, replacement);
                File.SetUnixFileMode(replacement, File.GetUnixFileMode(artifact)); File.Move(replacement, image, overwrite: true);
                Require(File.ReadAllBytes(image).SequenceEqual(File.ReadAllBytes(artifact)), "exact installed AppImage bytes");
                await Extract();
                await VerifyState(extracted, artifact, version, sentinel, true);
            }
            async Task Extract() { DeleteExtraction(); await Run(image, ["--appimage-extract"], root); }
            void DeleteExtraction()
            {
                Require(Path.GetDirectoryName(extracted) == root && Path.GetFileName(extracted) == "squashfs-root" && Path.GetDirectoryName(root) == work, "owned extraction cleanup boundary");
                if (Directory.Exists(extracted)) Directory.Delete(extracted, recursive: true);
            }
        }
    }

    private static async Task Run(string executable, string[] arguments, string directory, int expectedExitCode = 0)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        using var process = ProcessRunner.Start(new() { FileName = executable, Arguments = arguments }, directory);
        try { await process.WaitForExitAsync(timeout.Token); }
        catch { if (!process.HasExited) process.Kill(entireProcessTree: true); throw; }
        Require(process.ExitCode == expectedExitCode, Path.GetFileName(executable) + " exited " + process.ExitCode + ", expected " + expectedExitCode);
    }
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
