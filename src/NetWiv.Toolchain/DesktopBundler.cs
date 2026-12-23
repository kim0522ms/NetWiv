using System.Security;
using System.Security.Cryptography;
using System.Text;

namespace NetWiv.Toolchain;

/// <summary>Builds adopted native desktop formats using installed OS packaging tools.</summary>
public static partial class DesktopBundler
{
    private const string WebView2Client = "{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}";

    public static string[] ValidateFormats(DesktopConfiguration configuration, string rid, string? requested = null)
    {
        ToolchainCli.ValidateRid(rid);
        if (rid != ToolchainCli.HostRid()) throw new PlatformNotSupportedException("Native bundles must be built on their matching desktop OS and architecture.");
        var allowed = rid switch { "win-x64" => new[] { "msi", "nsis" }, "linux-x64" => ["deb", "rpm", "appimage"], "linux-arm64" => throw new PlatformNotSupportedException("Native bundles are not available for linux-arm64 yet. Distribute the published directory."), _ => ["app", "dmg"] };
        var formats = (requested?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            ?? (configuration.Deployment.Formats.Length == 0 ? allowed : configuration.Deployment.Formats)).Distinct(StringComparer.Ordinal).ToArray();
        if (formats.Length == 0 || formats.Any(format => !allowed.Contains(format, StringComparer.Ordinal)))
            throw new ArgumentException("The selected bundle formats are not valid for this desktop RID.");
        foreach (var format in formats)
        {
            _ = format switch
            {
                "msi" => RequireTool("candle.exe"), "nsis" => RequireTool("makensis.exe", "makensis"),
                "deb" => RequireTool("dpkg-deb"), "rpm" => RequireTool("rpmbuild"), "appimage" => RequireTool("appimagetool"),
                _ => RequireTool("codesign")
            };
            if (format == "msi")
            {
                _ = RequireTool("light.exe");
                var parts = configuration.Application.Version.Split('.').Select(int.Parse).ToArray();
                if (parts[0] > 255 || parts[1] > 255) throw new InvalidDataException("MSI versions require major and minor components in the range 0..255.");
            }
            if (format == "dmg") _ = RequireTool("hdiutil");
            if (format == "appimage" && (configuration.Deployment.AppImageRuntime is null || configuration.Application.LinuxIcon is null))
                throw new InvalidDataException("AppImage requires an explicit local deployment.appImageRuntime and application.linuxIcon.");
        }
        return formats;
    }

    public static async Task<string[]> BundlePublishedAsync(string directory, string rid, string publishDirectory,
        string outputDirectory, string? requested = null, bool noSign = false, CancellationToken cancellationToken = default, string? configurationPath = null)
    {
        var config = DesktopConfiguration.Load(directory, configurationPath);
        var publish = Path.GetFullPath(publishDirectory); var output = Path.GetFullPath(outputDirectory);
        var deployment = DeploymentPayload.Validate(publish, rid, config.Deployment.WhiteLabel);
        if ((config.Deployment.Ipc?.IdentifierMode == "opaque") != (deployment.IpcFingerprint is not null) ||
            deployment.ProtectedAssets != config.Deployment.ProtectAssets)
            throw new InvalidDataException("Published asset or IPC mode differs from deployment configuration.");
        void VerifyPublication(string root)
        {
            if (!deployment.ProtectedAssets && deployment.IpcFingerprint == null) return;
            string? contract = null;
            if (config.FrontendContractDirectory is { } outputPath && deployment.IpcFingerprint != null)
            {
                contract = Path.Combine(DesktopConfiguration.ResolveChild(directory, outputPath), "ipc.contract.json");
                if (!File.Exists(contract)) throw new InvalidDataException("Missing private IPC contract for the selected publication.");
            }
            var audit = new IpcAudit(contract);
            audit.DirectoryTree(root);
            if (audit.Failed) throw new InvalidDataException("Asset or IPC audit failed for the supplied publication.");
        }
        var formats = ValidateFormats(config, rid, requested);
        ToolchainCli.ValidateOutput(directory, config, output);
        if (Overlaps(publish, output)) throw new ArgumentException("Bundle output and publish payload must not overlap.");
        var binary = config.Application.ExecutableName + (rid == "win-x64" ? ".exe" : "");
        if (!File.Exists(Path.Combine(publish, binary))) throw new InvalidDataException("The published application executable is missing; build the configured application first.");
        if (config.Deployment.WhiteLabel) WhiteLabel.VerifyExecutable(Path.Combine(publish, binary));
        AssetPipeline.Inspect(publish);
        Directory.CreateDirectory(output);
        var temporary = Path.Combine(output, ".netwiv-staging-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporary);
        try
        {
            var payload = Path.Combine(temporary, "payload"); CopyTree(publish, payload);
            DeploymentResources.Stage(directory, config.Deployment.Resources, payload, config.Deployment.WhiteLabel);
            VerifyPublication(payload);
            if (rid == "win-x64" && !noSign)
            {
                await SignWindowsAsync(config, Path.Combine(payload, binary), directory, cancellationToken).ConfigureAwait(false);
                var managed = Path.Combine(payload, config.Application.ExecutableName + ".dll");
                if (File.Exists(managed)) await SignWindowsAsync(config, managed, directory, cancellationToken).ConfigureAwait(false);
            }
            if (config.Deployment.WhiteLabel) DeploymentPayload.CheckNames(payload);
            var results = new List<string>();
            foreach (var format in formats)
            {
                var work = Path.Combine(temporary, format); Directory.CreateDirectory(work);
                var artifact = format switch
                {
                    "msi" => await BuildMsiAsync(config, payload, binary, work, cancellationToken).ConfigureAwait(false),
                    "nsis" => await BuildNsisAsync(config, payload, binary, work, cancellationToken).ConfigureAwait(false),
                    "deb" => await BuildDebAsync(config, directory, payload, binary, work, cancellationToken).ConfigureAwait(false),
                    "rpm" => await BuildRpmAsync(config, directory, payload, binary, work, cancellationToken).ConfigureAwait(false),
                    "appimage" => await BuildAppImageAsync(config, directory, payload, binary, work, cancellationToken).ConfigureAwait(false),
                    _ => await BuildMacAsync(config, directory, payload, binary, work, format, noSign, cancellationToken).ConfigureAwait(false)
                };
                if (rid == "win-x64" && !noSign) await SignWindowsAsync(config, artifact, directory, cancellationToken).ConfigureAwait(false);
                var destination = Path.Combine(output, Path.GetFileName(artifact));
                if (Directory.Exists(artifact))
                {
                    if (Directory.Exists(destination)) throw new IOException("An app bundle already exists at the output path; choose an empty output directory.");
                    Directory.Move(artifact, destination);
                }
                else { RequireArtifact(artifact); File.Move(artifact, destination, overwrite: true); }
                results.Add(destination);
                Console.WriteLine("Bundled " + format + ".");
            }
            return results.ToArray();
        }
        finally
        {
            if (Path.GetDirectoryName(temporary) != output || !Path.GetFileName(temporary).StartsWith(".netwiv-staging-", StringComparison.Ordinal))
                throw new InvalidOperationException("Unexpected bundle staging path.");
            Directory.Delete(temporary, recursive: true);
        }
    }

    private static async Task<string> BuildNsisAsync(DesktopConfiguration config, string payload, string binary, string work, CancellationToken cancellation)
    {
        var output = Path.Combine(work, config.Application.ExecutableName + "-" + config.Application.Version + "-setup.exe");
        var script = Path.Combine(work, "installer.nsi");
        File.WriteAllText(script, RenderNsis(config, payload, binary, output), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        await Run(RequireTool("makensis.exe", "makensis"), ["/V2", script], work, cancellation).ConfigureAwait(false);
        return RequireArtifact(output);
    }

    private static async Task<string> BuildMsiAsync(DesktopConfiguration config, string payload, string binary, string work, CancellationToken cancellation)
    {
        var wxs = Path.Combine(work, "installer.wxs"); var obj = Path.Combine(work, "installer.wixobj");
        var output = Path.Combine(work, config.Application.ExecutableName + "-" + config.Application.Version + ".msi");
        File.WriteAllText(wxs, RenderMsi(config, payload, binary));
        await Run(RequireTool("candle.exe"), ["-nologo", "-arch", "x64", "-out", obj, wxs], work, cancellation).ConfigureAwait(false);
        var localization = Path.Combine(work, "strings.wxl");
        File.WriteAllText(localization, "<WixLocalization Culture=\"en-us\" Codepage=\"65001\" xmlns=\"http://schemas.microsoft.com/wix/2006/localization\" />");
        var args = new List<string> { "-nologo", "-cultures:en-us", "-loc", localization, "-out", output, obj };
        if (config.Deployment.Windows.AllowDirectorySelection) args.AddRange(["-ext", "WixUIExtension"]);
        await Run(RequireTool("light.exe"), args.ToArray(), work, cancellation).ConfigureAwait(false);
        return RequireArtifact(output);
    }

    private static Task SignWindowsAsync(DesktopConfiguration config, string file, string directory, CancellationToken cancellation)
    {
        var command = config.Deployment.Windows.SignCommand;
        return command is null ? Task.CompletedTask : ProcessRunner.RunAsync(new() { FileName = command.FileName,
            Arguments = command.Arguments.Select(argument => argument.Replace("{file}", file, StringComparison.Ordinal)).ToArray() }, directory, cancellation);
    }

    private static Task Run(string file, string[] arguments, string directory, CancellationToken cancellation) =>
        ProcessRunner.RunAsync(new() { FileName = file, Arguments = arguments }, directory, cancellation);

    private static string RequireTool(params string[] names)
    {
        var directories = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).ToList();
        if (OperatingSystem.IsWindows())
        {
            var programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            directories.Add(Path.Combine(programs, "NSIS"));
            directories.Add(Path.Combine(programs, "WiX Toolset v3.14", "bin"));
            directories.Add(Path.Combine(programs, "WiX Toolset v3.11", "bin"));
        }
        foreach (var directory in directories)
            foreach (var name in names)
            {
                var path = Path.Combine(directory.Trim('"'), name);
                if (File.Exists(path)) return path;
            }
        throw new NotSupportedException("Desktop bundling requires installed tool '" + names[0] + "'. No artifact was created.");
    }

    private static void CopyTree(string source, string destination)
    {
        var manifest = AssetPipeline.Inspect(source);
        Directory.CreateDirectory(destination);
        foreach (var entry in manifest.Assets)
        {
            var target = DesktopConfiguration.ResolveChild(destination, entry.Key);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var original = DesktopConfiguration.ResolveChild(source, entry.Key);
            File.Copy(original, target, overwrite: false);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(target, File.GetUnixFileMode(original));
        }
    }

    private static bool Overlaps(string first, string second)
    {
        static bool Contains(string parent, string child)
        { var relative = Path.GetRelativePath(parent, child); return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal); }
        return Contains(first, second) || Contains(second, first);
    }

    private static string RequireArtifact(string path) => File.Exists(path) && new FileInfo(path).Length > 0 ? path : throw new InvalidOperationException("The packaging tool did not create the expected artifact.");
    private static string Product(DesktopConfiguration config) => config.Application.Name;
    private static string Version(DesktopConfiguration config) => config.Application.Version;
    private static string Publisher(DesktopConfiguration config) => config.Application.Publisher;
    private static string WindowsInstallerIdentifier(DesktopConfiguration config) => config.Application.Identifier + ".desktop";
    private static string UpgradeCode(DesktopConfiguration config) => Uuid5(config.Application.Identifier + ":win-x64");
    private static string Xml(string value) => SecurityElement.Escape(value) ?? "";
    private static string EscapeNsis(string value) => value.Replace("$", "${U+24}${U+24}", StringComparison.Ordinal).Replace("\"", "$\\\"", StringComparison.Ordinal);
    private static string Uuid5(string value)
    {
        var ns = new Guid("6ba7b810-9dad-11d1-80b4-00c04fd430c8").ToByteArray(); Swap(ns);
        var input = ns.Concat(Encoding.UTF8.GetBytes(value)).ToArray(); var hash = SHA1.HashData(input);
        hash[6] = (byte)((hash[6] & 15) | 0x50); hash[8] = (byte)((hash[8] & 63) | 0x80);
        var bytes = hash[..16]; Swap(bytes); return new Guid(bytes).ToString("D").ToUpperInvariant();
        static void Swap(byte[] bytes) { Array.Reverse(bytes, 0, 4); Array.Reverse(bytes, 4, 2); Array.Reverse(bytes, 6, 2); }
    }
}
