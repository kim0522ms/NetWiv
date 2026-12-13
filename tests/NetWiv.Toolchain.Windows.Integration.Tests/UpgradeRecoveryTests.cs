using System.Diagnostics;
using System.Runtime.Versioning;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Win32;
using NetWiv.Toolchain;

[SupportedOSPlatform("windows")]
internal static class UpgradeRecoveryTests
{
    internal static async Task RunAsync(string temporary, string? packageFeed, string packageVersion, bool perMachine = false)
    {
        foreach (var mode in new[] { "managed", "aot" }) await RunModeAsync(temporary, mode, packageFeed, packageVersion, perMachine);
    }

    private static async Task RunModeAsync(string temporary, string mode, string? packageFeed, string packageVersion, bool perMachine)
    {
        temporary = Path.Combine(temporary, perMachine ? "machine" : "user");
        Directory.CreateDirectory(temporary);
        var application = Path.Combine(temporary, "upgrade-application-" + mode);
        var identity = "com.netwiv.fixture.upgrade" + Guid.NewGuid().ToString("N");
        Starter.Create(application, packageVersion, packageFeed is null ? RepositoryRoot() : null, packageFeed);
        Configure(application, identity, "2.3.4", perMachine);
        PrepareNativeProbe(application, mode);
        var payload = Path.Combine(temporary, mode + "-payload");
        Require(await Run("dotnet", ["publish", "App.csproj", "--disable-build-servers", "-c", "Release", "-r", "win-x64", "--self-contained", "true",
            "-p:PublishAot=" + (mode == "aot" ? "true" : "false"), "-p:NetWivApplicationAssemblyName=Fixture", "--artifacts-path", Path.Combine(temporary, mode + "-compilation"), "-o", payload, "-m:1"], application) == 0, mode + " fixture publish");
        if (packageFeed is not null) VerifyPackageRestore(application, Path.Combine(temporary, mode + "-compilation"), packageVersion);
        Require(File.Exists(Path.Combine(payload, "Fixture.dll")) == (mode == "managed") &&
            File.Exists(Path.Combine(payload, "coreclr.dll")) == (mode == "managed"), "published " + mode + " runtime shape");
        // BundlePublishedAsync stages configured resources in its own copy, not the publish directory.
        var ownedFiles = AssetPipeline.Inspect(payload).Assets.Select(entry => entry.Key)
            .Union(new[] { "resources/state.txt", "resources/retired.txt", "resources/introduced.txt" }, StringComparer.Ordinal).ToArray();
        foreach (var format in new[] { "msi", "nsis" })
        {
            var formatIdentity = identity + "." + format;
            Configure(application, formatIdentity, "2.3.4", perMachine);
            var older = (await DesktopBundler.BundlePublishedAsync(application, "win-x64", payload, Path.Combine(application, format, "older"), format, noSign: true)).Single();
            Configure(application, formatIdentity, "2.3.5", perMachine);
            var newer = (await DesktopBundler.BundlePublishedAsync(application, "win-x64", payload, Path.Combine(application, format, "newer"), format, noSign: true)).Single();
            await VerifyAsync(format, formatIdentity, application, older, newer, mode, ownedFiles, perMachine);
        }
    }

    private static void VerifyPackageRestore(string application, string compilation, string version)
    {
        Require(!XDocument.Load(Path.Combine(application, "App.csproj")).Descendants().Any(element => element.Name.LocalName == "ProjectReference"), "package-only installer fixture has no project references");
        var assetsPath = Directory.EnumerateFiles(compilation, "project.assets.json", SearchOption.AllDirectories).Single();
        using var assets = JsonDocument.Parse(File.ReadAllText(assetsPath));
        var required = new HashSet<string>(new[] { "NetWiv.Desktop", "NetWiv.Desktop.Assets", "NetWiv.Desktop.Windows", "NetWiv.Desktop.Sdk", "NetWiv.Desktop.Generators" }, StringComparer.Ordinal);
        foreach (var library in assets.RootElement.GetProperty("libraries").EnumerateObject().Where(library => library.Name.StartsWith("NetWiv.", StringComparison.Ordinal)))
        {
            var parts = library.Name.Split('/');
            Require(parts.Length == 2 && parts[1] == version && library.Value.GetProperty("type").GetString() == "package", "exact owned installer package version");
            required.Remove(parts[0]);
        }
        Require(required.Count == 0, "all desktop installer framework dependencies restored from packages");
        var folders = assets.RootElement.GetProperty("packageFolders").EnumerateObject().Select(folder => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder.Name))).ToArray();
        Require(folders.Length == 1 && string.Equals(folders[0], Path.Combine(application, ".netwiv", "packages"), StringComparison.OrdinalIgnoreCase), "fresh fixture-only package cache");
    }

    private static async Task VerifyAsync(string format, string identity, string application, string older, string newer, string mode, string[] ownedFiles, bool perMachine)
    {
        var install = Path.Combine(application, format, "installed");
        Directory.CreateDirectory(install);
        var unrelated = Path.Combine(install, "unrelated-user-file.txt"); File.WriteAllText(unrelated, "preserve");
        var newerProduct = format == "msi" ? await ReadMsiAsync(newer, application) : null;
        var olderProduct = format == "msi" ? await ReadMsiAsync(older, application) : null;
        if (olderProduct is not null && newerProduct is not null)
        {
            Require(olderProduct.UpgradeCode == newerProduct.UpgradeCode && olderProduct.ProductCode != newerProduct.ProductCode, "stable UpgradeCode and distinct MSI products");
            Require(olderProduct.Version == "2.3.4" && newerProduct.Version == "2.3.5", "actual MSI package versions");
        }
        try
        {
            Require(await Install(older, selectDirectory: true) == 0, format + " initial installation");
            await VerifyState("2.3.4", upgraded: false);
            if (format == "nsis")
            {
                var recovery = Path.Combine(install, ".app-recovery.exe");
                Require(File.ReadAllBytes(recovery).SequenceEqual(File.ReadAllBytes(older)), "NSIS retained exact recovery package");
            }
            Require(await Install(newer, selectDirectory: false) == 0, format + " upgrade without a new directory override");
            await VerifyState("2.3.5", upgraded: true);
            var registeredVersion = ReadVersion(newerProduct);
            Require(registeredVersion == "2.3.5", "installed version must be 2.3.5, actual: " + (registeredVersion ?? (format == "msi" ? "<missing; MSI status 1605>" : "<missing>")));
            if (format == "msi")
            {
                Require(ReadVersion(olderProduct) is null, "older MSI product removed during major upgrade");
                File.Delete(Path.Combine(install, "resources", "state.txt"));
                Require(await Run("msiexec.exe", ["/fa", newer, "/qn"], application) == 0, "MSI forced file repair");
                await VerifyState("2.3.5", upgraded: true);
                Require(await Install(older, selectDirectory: false) == 1603, "MSI major upgrade rejects a downgrade");
                Require(ReadVersion(newerProduct) == "2.3.5", "downgrade refusal preserves installed product");
                await VerifyState("2.3.5", upgraded: true);
            }
            else
            {
                File.Delete(Path.Combine(install, "resources", "state.txt"));
                Require(await Install(newer, selectDirectory: false) == 0, "NSIS same-version reinstall recovery");
                await VerifyState("2.3.5", upgraded: true);
                Require(ReadVersion(null) == "2.3.5", "NSIS reinstall preserves registered version");
            }
        }
        finally
        {
            if (format == "msi")
            {
                foreach (var product in new[] { newerProduct!, olderProduct! })
                {
                    var result = await Run("msiexec.exe", ["/x", product.ProductCode, "/qn"], application);
                    Require(result is 0 or 1605, "remove only owned MSI fixture products");
                }
            }
            else if (File.Exists(Path.Combine(install, "uninstall.exe")))
                Require(await Run(Path.Combine(install, "uninstall.exe"), ["/S", "_?=" + install], application) == 0, "owned NSIS fixture removal");
        }
        Require(!File.Exists(Path.Combine(install, ".app-recovery.exe")), "recovery package removed");
        foreach (var file in ownedFiles)
            Require(!File.Exists(DesktopConfiguration.ResolveChild(install, file)), "upgraded package file removed: " + file);
        Require(File.ReadAllText(unrelated) == "preserve" && ReadVersion(newerProduct) is null, "uninstall preserves unrelated data and removes own registration");
        Console.WriteLine("PASS: " + mode + " " + format + " owned upgrade, " + (format == "msi" ? "repair and downgrade refusal" : "same-version reinstall recovery") + ", native resource IPC and removal.");

        async Task VerifyState(string version, bool upgraded)
        {
            Require(File.ReadAllText(Path.Combine(install, "resources", "state.txt")) == version && File.ReadAllText(unrelated) == "preserve", "installed resource bytes and unrelated data");
            Require(File.Exists(Path.Combine(install, "resources", "retired.txt")) == !upgraded &&
                File.Exists(Path.Combine(install, "resources", "introduced.txt")) == upgraded, "removed and newly introduced owned files");
            Require(await Run(Path.Combine(install, "Fixture.exe"), [version], install) == 0, "installed native frontend/resource IPC " + version);
        }
        Task<int> Install(string package, bool selectDirectory) => format == "msi"
            ? Run("msiexec.exe", selectDirectory ? ["/i", package, "/qn", "INSTALLDIR=" + install] : ["/i", package, "/qn"], application)
            : Run(package, selectDirectory ? ["/S", "/D=" + install] : ["/S"], application);
        string? ReadVersion(MsiProduct? product)
        {
            if (product is not null)
            {
                var version = MsiValue(product.ProductCode, "VersionString", perMachine);
                if (version is not null)
                    Require(string.Equals(Path.TrimEndingDirectorySeparator(MsiValue(product.ProductCode, "InstallLocation", perMachine)!), install, StringComparison.OrdinalIgnoreCase), "registered isolated MSI install location");
                return version;
            }
            using var registry = RegistryKey.OpenBaseKey(perMachine ? RegistryHive.LocalMachine : RegistryHive.CurrentUser, RegistryView.Registry64);
            using var key = registry.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + identity + ".desktop");
            if (key is not null) Require((string?)key.GetValue("InstallLocation") == install || (string?)key.GetValue("InstallLocation") == install + "\\", "registered isolated install location");
            return (string?)key?.GetValue("DisplayVersion");
        }
    }

    private static string? MsiValue(string product, string property, bool perMachine)
    {
        var value = new StringBuilder(4096);
        uint length = (uint)value.Capacity;
        // Query only this fixture in its selected install scope.
        var result = MsiGetProductInfoEx(product, null, perMachine ? 4u : 2u, property, value, ref length);
        if (result == 1605) return null;
        Require(result == 0, "MSI owned product property " + property + " query failed: " + result);
        return value.ToString();
    }

    [DllImport("msi.dll", EntryPoint = "MsiGetProductInfoExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiGetProductInfoEx(string product, string? userSid, uint context, string property, StringBuilder value, ref uint length);

    private static async Task<MsiProduct> ReadMsiAsync(string package, string application)
    {
        var source = package + ".wxs";
        Require(await Run("dark.exe", ["-nologo", package, source], application) == 0, "read actual MSI product metadata");
        XNamespace ns = "http://schemas.microsoft.com/wix/2006/wi";
        var product = XDocument.Load(source).Descendants(ns + "Product").Single();
        return new(Guid.Parse(product.Attribute("Id")!.Value).ToString("B").ToUpperInvariant(),
            Guid.Parse(product.Attribute("UpgradeCode")!.Value).ToString("B").ToUpperInvariant(), product.Attribute("Version")!.Value);
    }

    private static void Configure(string application, string identity, string version, bool perMachine)
    {
        File.WriteAllText(Path.Combine(application, "state.txt"), version);
        var extra = version == "2.3.4" ? "retired.txt" : "introduced.txt";
        File.WriteAllText(Path.Combine(application, extra), "owned " + version);
        File.WriteAllText(Path.Combine(application, "netwiv.conf.json"), JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            application = new { identifier = identity, name = "Upgrade fixture", version, executableName = "Fixture" },
            deployment = new { resources = new[] { "state.txt", extra }, windows = new { scope = perMachine ? "perMachine" : "currentUser", startMenu = false, desktop = false } }
        }));
    }

    private static void PrepareNativeProbe(string application, string mode)
    {
        var path = Path.Combine(application, "Program.cs");
        var source = File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("internal static class Program\n{", "internal static class Program\n{\n    internal static readonly TaskCompletionSource<string> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);", StringComparison.Ordinal)
            .Replace("builder.Permissions.AllowLocal(\"greet\");", "builder.Permissions.AllowLocal(\"greet\");\n        builder.Permissions.AllowLocal(\"installer.state\");\n        builder.Permissions.AllowLocal(\"installer.ack\");", StringComparison.Ordinal);
        var creation = "new WebViewOptions { Source = developmentSource, LocalPath = \"index.html\", ResourceHandler = assets.HandleAsync });";
        const string main = "private static void Main()\n    {";
        if (!source.Contains(creation, StringComparison.Ordinal) || !source.Contains(main, StringComparison.Ordinal)) throw new InvalidOperationException("The generated Starter changed; update the native installer fixture.");
        source = source.Replace(main, main + "\n        if (System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported != " +
            (mode == "managed" ? "true" : "false") + ") throw new InvalidOperationException(\"Installed runtime mode differs from the published fixture.\");", StringComparison.Ordinal);
        var profile = JsonSerializer.Serialize(Path.Combine(application, "owned-profile"));
        source = source.Replace(creation, creation.Replace("ResourceHandler = assets.HandleAsync", "ResourceHandler = assets.HandleAsync, ProfileDirectory = " + profile, StringComparison.Ordinal) + "\n            try\n            {\n                var receipt = await Completion.Task.WaitAsync(TimeSpan.FromSeconds(30));\n                if (receipt != \"Hello World:\" + Environment.GetCommandLineArgs()[1]) throw new InvalidOperationException(\"Installed resource/frontend IPC failed.\");\n            }\n            finally { await session.StopAsync(); }", StringComparison.Ordinal);
        File.WriteAllText(path, source + """

            internal static class InstallerProbe
            {
                [DesktopEndpoint("installer.state")]
                public static string State(string request) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "resources", "state.txt"));
                [DesktopEndpoint("installer.ack")]
                public static string Acknowledge(string value) { Program.Completion.TrySetResult(value); return value; }
            }
            """);
        File.WriteAllText(Path.Combine(application, "wwwroot", "app.js"), """
            import { connectDesktopClient, defineEndpoint } from './netwiv-desktop.js';
            const client = await connectDesktopClient({ timeoutMs: 10000 });
            try {
              const greeting = await client.invoke(defineEndpoint('greet'), 'World');
              const state = await client.invoke(defineEndpoint('installer.state'), '');
              await client.invoke(defineEndpoint('installer.ack'), greeting + ':' + state);
            } catch (error) {
              await client.invoke(defineEndpoint('installer.ack'), 'failure:' + error.message);
            } finally { client.dispose(); }
            """);
    }

    private static async Task<int> Run(string executable, string[] arguments, string directory)
    {
        var info = new ProcessStartInfo(executable) { WorkingDirectory = directory, UseShellExecute = false };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        info.Environment["DOTNET_PROCESSOR_COUNT"] = "2";
        info.Environment.Remove("NUGET_PACKAGES"); // Only fixture children use the scoped NuGet.Config cache.
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Cannot start the owned installer fixture process.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch { if (!process.HasExited) process.Kill(entireProcessTree: true); throw; }
        return process.ExitCode;
    }
    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "src", "NetWiv.Toolchain", "NetWiv.Toolchain.csproj"))) return directory.FullName;
        throw new InvalidOperationException("Run the installer fixture from its repository build output.");
    }
    private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    private sealed record MsiProduct(string ProductCode, string UpgradeCode, string Version);
}
