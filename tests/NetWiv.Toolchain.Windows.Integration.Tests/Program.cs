using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Win32;
using NetWiv.Toolchain;
using NetWiv.Desktop.Integration;

var options = new List<string>();
string? packageFeed = null;
string? packageVersion = null;
for (var index = 0; index < args.Length; index++)
{
    var option = args[index];
    if (option is "--package-feed" or "--package-version")
    {
        if (++index >= args.Length || string.IsNullOrWhiteSpace(args[index]) || args[index].StartsWith("--", StringComparison.Ordinal))
            throw new ArgumentException(option + " requires a nonempty value.");
        if (option == "--package-feed")
        {
            if (packageFeed is not null) throw new ArgumentException("Duplicate package feed.");
            packageFeed = Path.GetFullPath(args[index]);
        }
        else
        {
            if (packageVersion is not null) throw new ArgumentException("Duplicate package version.");
            packageVersion = args[index];
        }
    }
    else if (option is "--nsis-lifecycle" or "--msi-lifecycle" or "--compile-installers" or "--upgrade-recovery" or "--machine-upgrade-recovery") options.Add(option);
    else throw new ArgumentException("Unknown installer test option.");
}
if (packageFeed is not null && (!Directory.Exists(packageFeed) || !(options.Contains("--upgrade-recovery") || options.Contains("--machine-upgrade-recovery"))))
    throw new ArgumentException("An existing package feed requires --upgrade-recovery or --machine-upgrade-recovery.");
if (packageVersion is not null && packageFeed is null) throw new ArgumentException("--package-version requires --package-feed.");

var temporary = Path.Combine(Path.GetTempPath(), "netwiv-installer-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(temporary);
try
{
    var payload = Path.Combine(temporary, "payload");
    Directory.CreateDirectory(payload);
    File.WriteAllText(Path.Combine(payload, "Fixture.exe"), "synthetic installer payload, never executed");
    DeploymentPayload.Write(payload, "win-x64", "none");
    foreach (var scope in new[] { "currentUser", "perMachine" }) VerifySource(scope, payload, temporary);
    Console.WriteLine("PASS: Windows installer integration render contracts (both scopes).");
    if (options.Count > 0)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Installer lifecycle requires Windows.");
        string[] formats = options.Contains("--compile-installers") ? ["nsis", "msi"]
            : options.Where(argument => argument is "--nsis-lifecycle" or "--msi-lifecycle").Select(argument => argument == "--nsis-lifecycle" ? "nsis" : "msi").Distinct().ToArray();
        foreach (var format in formats)
            await VerifyLifecycle(format, temporary, payload, options.Contains("--" + format + "-lifecycle"));
        if (options.Contains("--upgrade-recovery")) await UpgradeRecoveryTests.RunAsync(temporary, packageFeed, packageVersion ?? ToolchainCli.CurrentPackageVersion);
        if (options.Contains("--machine-upgrade-recovery")) await UpgradeRecoveryTests.RunAsync(temporary, packageFeed, packageVersion ?? ToolchainCli.CurrentPackageVersion, perMachine: true);
    }
}
finally
{
    if (Path.GetDirectoryName(temporary) != Path.TrimEndingDirectorySeparator(Path.GetTempPath()) || !Path.GetFileName(temporary).StartsWith("netwiv-installer-", StringComparison.Ordinal))
        throw new InvalidOperationException("Unexpected installer fixture path.");
    var deadline = DateTime.UtcNow.AddSeconds(15);
    while (true)
    {
        try { Directory.Delete(temporary, recursive: true); break; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException && DateTime.UtcNow < deadline) { await Task.Delay(100); }
    }
}

static DesktopConfiguration Configuration(string identity, string scope = "currentUser") => new()
{
    Application = new()
    {
        Identifier = identity, Name = "Integration fixture", ExecutableName = "Fixture", Description = "Candidate handlers",
        Integration = new()
        {
            Protocols = ["netwiv-fixture-" + identity.Split('.').Last()],
            FileAssociations = [new() { Extension = ".nw" + identity.Split('.').Last(), MimeType = "application/x-netwiv-fixture" }],
            Autostart = new() { Arguments = ["--background", "two words", "quote\"inside", "trailing\\", "", "$literal", "[literal]"] }
        }
    },
    Deployment = new() { Windows = new() { Scope = scope, StartMenu = false, Desktop = false, Arguments = ["shortcut-only"] } }
};

static void VerifySource(string scope, string payload, string temporary)
{
    var config = Configuration("com.netwiv.fixture.source", scope);
    var identity = config.Application.Identifier;
    var hive = scope == "currentUser" ? "HKCU" : "HKLM";
    var xml = XDocument.Parse(DesktopBundler.RenderMsi(config, payload, "Fixture.exe"));
    XNamespace ns = "http://schemas.microsoft.com/wix/2006/wi";
    var components = xml.Descendants(ns + "Component").Where(element => element.Attribute("Id")!.Value.StartsWith("Integration", StringComparison.Ordinal)).ToArray();
    Assert(components.Length == 12, "one native component per integration value");
    Assert(components.All(element => element.Attribute("Win64")!.Value == "yes"), "64-bit registry view");
    var values = components.Select(element => element.Element(ns + "RegistryValue")!).ToArray();
    Assert(values.All(element => element.Attribute("Root")!.Value == hive), "configured scope");
    Assert(values.All(element => element.Attribute("KeyPath")!.Value == "yes"), "native ownership and repair");
    Assert(values.Any(element => element.Attribute("Key")!.Value == @"Software\Classes\.nwsource\OpenWithProgids" && element.Attribute("Name")!.Value == identity + ".Open"), "OpenWithProgids candidate");
    Assert(values.Any(element => element.Attribute("Key")!.Value == @"Software\RegisteredApplications" && element.Attribute("Name")!.Value == identity), "registered application");
    Assert(values.Where(element => element.Attribute("Key")!.Value.EndsWith(@"\shell\open\command", StringComparison.Ordinal)).All(element => element.Attribute("Value")!.Value == "\"[NETWIVTARGET]\" \"%1\""), "quoted handler command has no shortcut arguments");
    Assert(values.Single(element => element.Attribute("Key")!.Value.EndsWith(@"\Run", StringComparison.Ordinal)).Attribute("Value")!.Value == "\"[NETWIVTARGET]\" \"--background\" \"two words\" \"quote\\\"inside\" \"trailing\\\\\" \"\" \"$$literal\" \"[\\[]literal[\\]]\"", "autostart arguments preserve CRT quoting and MSI literals");
    Assert(!xml.Descendants(ns + "CustomAction").Any(element => element.Attribute("Id")?.Value.StartsWith("Integration", StringComparison.Ordinal) == true), "native MSI registration");
    var script = DesktopBundler.RenderNsis(config, payload, "Fixture.exe", Path.Combine(temporary, "setup.exe"));
    Assert(script.Contains("RecoverySha256", StringComparison.Ordinal) && script.Contains(".app-recovery.exe", StringComparison.Ordinal), "NSIS owned recovery package and digest");
    Assert(!script.Contains("Get-FileHash", StringComparison.OrdinalIgnoreCase), "NSIS hashing must not require PowerShell utility modules");
    Assert(xml.Descendants(ns + "MajorUpgrade").Single().Attribute("Schedule")?.Value == "afterInstallInitialize", "previous MSI removal is in the rollback transaction");
    Assert(xml.Descendants(ns + "RegistrySearch").Any(value => value.Attribute("Id")?.Value == "AlternateInstallPath"), "cross-brand MSI install path lookup");
    Assert(script.Contains("EnumRegValue $0 " + hive, StringComparison.Ordinal), "occupied values checked regardless of registry type");
    Assert(script.IndexOf("integration_preflight_done:", StringComparison.Ordinal) < script.IndexOf("  File /r", StringComparison.Ordinal), "collision check before copying payload");
    Assert(script.Contains("OwnerExecutable", StringComparison.Ordinal) && script.Contains("integration_preserve_", StringComparison.Ordinal), "receipt and value guards");
    foreach (var line in script.Split('\n').Where(line => line.Contains("DeleteRegKey", StringComparison.Ordinal) && !line.Contains(@"CurrentVersion\Uninstall", StringComparison.Ordinal)))
        Assert(line.Contains("DeleteRegKey /ifempty", StringComparison.Ordinal), "no recursive registry cleanup");
    Assert(!script.Contains("UserChoice", StringComparison.Ordinal) && !script.Contains("Software\\Classes\\netwiv-fixture-source\"", StringComparison.Ordinal), "no default-handler hijack");
    config.Application.Integration = new();
    Assert(!DesktopBundler.RenderNsis(config, payload, "Fixture.exe", "setup.exe").Contains("OwnerExecutable", StringComparison.Ordinal), "empty declaration adds no receipt");
    Assert(!DesktopBundler.RenderMsi(config, payload, "Fixture.exe").Contains("System.AppUserModel.ID", StringComparison.Ordinal), "notification identity is opt-in");
    config.Application.Integration.WindowsNotificationShortcut = true;
    Throws<InvalidDataException>(() => DesktopBundler.RenderNsis(config, payload, "Fixture.exe", "setup.exe"));
    Throws<InvalidDataException>(() => DesktopBundler.RenderMsi(config, payload, "Fixture.exe"));
    config.Deployment.Windows.StartMenu = true;
    config.Deployment.Windows.Desktop = true;
    var notificationXml = XDocument.Parse(DesktopBundler.RenderMsi(config, payload, "Fixture.exe"));
    var property = notificationXml.Descendants(ns + "ShortcutProperty").Single();
    Assert(property.Attribute("Key")!.Value == "System.AppUserModel.ID" && property.Attribute("Value")!.Value == identity && property.Parent!.Attribute("Id")!.Value == "AppShortcut", "native MSI AUMID only on Start Menu shortcut");
    var notificationScript = DesktopBundler.RenderNsis(config, payload, "Fixture.exe", "setup.exe");
    Assert(notificationScript.Contains("${IPropertyStore::SetValue}", StringComparison.Ordinal) && notificationScript.Contains("${IPersistFile::Save}", StringComparison.Ordinal), "real ShellLink property persistence");
    Assert(notificationScript.Contains("notification_compare_link:", StringComparison.Ordinal) && !notificationScript.Contains("ToastActivator", StringComparison.Ordinal), "full-byte ownership check without activation CLSID");
    File.WriteAllText(Path.Combine(payload, ".netwiv-notification-shortcut.lnk"), "occupied");
    try { Throws<InvalidDataException>(() => DesktopBundler.RenderNsis(config, payload, "Fixture.exe", "setup.exe")); }
    finally { File.Delete(Path.Combine(payload, ".netwiv-notification-shortcut.lnk")); }
    config.Application.Identifier = "org." + new string('a', 125);
    Throws<InvalidDataException>(() => config.Application.Validate(temporary));
    config.Application.Integration.WindowsNotificationShortcut = false;
    config.Application.Validate(temporary); // The AUMID limit must not narrow ordinary application IDs.
}

[SupportedOSPlatform("windows")]
static async Task VerifyLifecycle(string format, string temporary, string payload, bool executeLifecycle)
{
    var suffix = "f" + Guid.NewGuid().ToString("N")[..20];
    var config = Configuration("com.netwiv.fixture." + suffix);
    config.Application.Name = "Integration fixture O'Brien";
    config.Application.Integration.WindowsNotificationShortcut = true;
    config.Deployment.Windows.StartMenu = true;
    var identity = config.Application.Identifier;
    var extension = config.Application.Integration.FileAssociations[0].Extension;
    var protocol = config.Application.Integration.Protocols[0];
    var application = Path.Combine(temporary, format);
    Directory.CreateDirectory(application);
    File.WriteAllText(Path.Combine(application, "App.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
    File.WriteAllText(Path.Combine(application, "netwiv.conf.json"), JsonSerializer.Serialize(new
    {
        schemaVersion = 1, project = "App.csproj", assetsDirectory = "wwwroot",
        application = new { identifier = identity, name = config.Application.Name, executableName = "Fixture", integration = new
        {
            protocols = new[] { protocol }, fileAssociations = new[] { new { extension, mimeType = "application/x-netwiv-fixture" } },
            autostart = new { arguments = config.Application.Integration.Autostart!.Arguments }, windowsNotificationShortcut = true
        } },
        deployment = new { windows = new { startMenu = true, desktop = false, arguments = config.Deployment.Windows.Arguments } }
    }));
    var invalidConfiguration = File.ReadAllText(Path.Combine(application, "netwiv.conf.json")).Replace("\"startMenu\":true", "\"startMenu\":false", StringComparison.Ordinal);
    File.WriteAllText(Path.Combine(application, "invalid.conf.json"), invalidConfiguration);
    Throws<InvalidDataException>(() => DesktopConfiguration.Load(application, "invalid.conf.json"));
    File.Delete(Path.Combine(application, "invalid.conf.json"));
    var source = DesktopBundler.RenderNsis(config, payload, "Fixture.exe", "setup.exe");
    var relativeLink = Regex.Match(source, "CreateShortcut \\\"\\$SMPROGRAMS\\\\([^\\\"]+)\\\"").Groups[1].Value;
    Assert(relativeLink.Length > 0, "own shortcut source path");
    var notificationLink = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), relativeLink);
    if (format == "msi")
    {
        XNamespace ns = "http://schemas.microsoft.com/wix/2006/wi";
        var msiSource = XDocument.Parse(DesktopBundler.RenderMsi(config, payload, "Fixture.exe"));
        var folder = msiSource.Descendants(ns + "Directory").Single(element => element.Attribute("Id")?.Value == "ApplicationProgramsFolder");
        notificationLink = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), folder.Attribute("Name")!.Value,
            folder.Descendants(ns + "Shortcut").Single().Attribute("Name")!.Value + ".lnk");
    }
    Assert(!File.Exists(notificationLink) && !Directory.Exists(notificationLink), "synthetic shortcut fixture path must be unoccupied");
    var artifact = (await DesktopBundler.BundlePublishedAsync(application, "win-x64", payload, Path.Combine(application, "bundles"), format, noSign: true)).Single();
    if (!executeLifecycle) { Console.WriteLine("PASS: " + format + " notification installer compile (no installation)."); return; }
    var install = Path.Combine(application, "installed");
    using var registry = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
    var runKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    var candidates = @"Software\Classes\" + extension + @"\OpenWithProgids";
    var appKey = @"Software\" + identity;
    var progId = @"Software\Classes\" + identity + ".Open";
    var installed = false;
    try
    {
        if (format == "nsis")
        {
            Directory.CreateDirectory(notificationLink);
            File.WriteAllText(Path.Combine(notificationLink, "foreign-fixture"), "preserve");
            Assert(await Install() == 2 && File.ReadAllText(Path.Combine(notificationLink, "foreign-fixture")) == "preserve", "occupied shortcut directory preserved");
            File.Delete(Path.Combine(notificationLink, "foreign-fixture"));
            Directory.Delete(notificationLink);
            File.WriteAllBytes(notificationLink, ReplacementLink());
            Assert(await Install() == 2 && WindowsNotificationShortcut.Read(File.ReadAllBytes(notificationLink)).ApplicationId == identity, "preexisting same-AUMID shortcut has no ownership");
            File.Delete(notificationLink);
            using (var key = registry.CreateSubKey(runKey)) key.SetValue(identity, 17, RegistryValueKind.DWord);
            Assert(await Run(artifact, ["/S", "/D=" + install], application) == 2, "NSIS rejects occupied value of another registry type");
            Assert((int?)Read(runKey, identity) == 17 && !File.Exists(Path.Combine(install, "Fixture.exe")), "collision preserves registry and avoids payload copy");
            using (var key = registry.OpenSubKey(runKey, true)) key!.DeleteValue(identity);
        }
        var installResult = await Install();
        Assert(installResult == 0, "installer succeeded: " + installResult);
        installed = true;
        Assert(File.Exists(Path.Combine(install, "Fixture.exe")), "payload installed");
        if (format == "nsis")
        {
            var expected = System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(artifact));
            var recovery = Path.Combine(install, ".app-recovery.exe");
            Assert(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(recovery)).SequenceEqual(expected), "recovery installer matches source");
            Assert((string?)Read(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + identity + ".desktop", "RecoverySha256") == Convert.ToHexString(expected), "registered recovery digest matches source");
        }
        var notification = WindowsNotificationShortcut.Read(File.ReadAllBytes(notificationLink));
        Assert(notification.ApplicationId == identity && notification.Target == Path.Combine(install, "Fixture.exe") && notification.Arguments == config.Deployment.Windows.CommandLine, "installed native ShellLink AUMID, target and literal arguments");
        Assert((string?)Read(candidates, identity + ".Open") == "", "file candidate installed");
        Assert((string?)Read(@"Software\RegisteredApplications", identity) == appKey + @"\Capabilities", "registered application installed");
        Assert((string?)Read(appKey + @"\Capabilities\URLAssociations", protocol) == identity + ".Protocol." + protocol, "protocol candidate installed");
        var commandKey = progId + @"\shell\open\command";
        Assert((string?)Read(commandKey, "") == "\"" + Path.Combine(install, "Fixture.exe") + "\" \"%1\"", "installed executable command");
        Assert((string?)Read(runKey, identity) == "\"" + Path.Combine(install, "Fixture.exe") + "\" \"--background\" \"two words\" \"quote\\\"inside\" \"trailing\\\\\" \"\" \"$literal\" \"[literal]\"", "installed autostart literal arguments");
        using (var key = registry.CreateSubKey(progId)) key.SetValue("ForeignFixtureValue", "preserve");
        using (var key = registry.CreateSubKey(candidates)) key.SetValue("ForeignFixtureProgId", "preserve");
        if (format == "nsis")
        {
            using var key = registry.CreateSubKey(runKey);
            key.SetValue(identity, "external replacement");
        }
        Assert(await Uninstall() == 0, "uninstaller succeeded");
        installed = false;
        Assert(!File.Exists(Path.Combine(install, "Fixture.exe")), "payload removed");
        Assert(!File.Exists(notificationLink), "unchanged owned notification shortcut removed");
        Assert(Read(candidates, identity + ".Open") is null && Read(@"Software\RegisteredApplications", identity) is null, "candidate values removed");
        Assert((string?)Read(progId, "ForeignFixtureValue") == "preserve" && (string?)Read(candidates, "ForeignFixtureProgId") == "preserve", "unrelated values survive uninstall");
        Assert(format == "nsis" ? (string?)Read(runKey, identity) == "external replacement" : Read(runKey, identity) is null, "format-specific owned-value cleanup");
        if (format == "nsis")
        {
            using (var key = registry.OpenSubKey(runKey, true)) key!.DeleteValue(identity);
            Assert(await Install() == 0, "fresh fixture notification reinstall");
            installed = true;
            var replacement = ReplacementLink();
            File.WriteAllBytes(notificationLink, replacement);
            Assert(await Uninstall() == 0, "uninstall after external same-AUMID replacement");
            installed = false;
            Assert(File.ReadAllBytes(notificationLink).AsSpan().SequenceEqual(replacement), "same AUMID does not authorize deletion of replacement bytes");
        }
        Console.WriteLine("PASS: " + format + " current-user integration install, ownership and removal.");
    }
    finally
    {
        if (installed) await Uninstall();
        if (Directory.Exists(notificationLink))
        {
            File.Delete(Path.Combine(notificationLink, "foreign-fixture"));
            if (!Directory.EnumerateFileSystemEntries(notificationLink).Any()) Directory.Delete(notificationLink);
        }
        else if (File.Exists(notificationLink)) File.Delete(notificationLink);
        var notificationDirectory = Path.GetDirectoryName(notificationLink)!;
        if (Directory.Exists(notificationDirectory) && !Directory.EnumerateFileSystemEntries(notificationDirectory).Any()) Directory.Delete(notificationDirectory);
        // Only synthetic per-run fixture namespaces and named shared values are removed.
        foreach (var key in new[] { appKey, progId, @"Software\Classes\" + identity + ".Protocol." + protocol, @"Software\Classes\" + extension,
            @"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + identity + ".desktop" }) registry.DeleteSubKeyTree(key, throwOnMissingSubKey: false);
        foreach (var key in new[] { runKey, @"Software\RegisteredApplications" })
        { using var shared = registry.OpenSubKey(key, true); shared?.DeleteValue(identity, throwOnMissingValue: false); }
    }
    object? Read(string key, string name) { using var child = registry.OpenSubKey(key); return child?.GetValue(name); }
    byte[] ReplacementLink() => WindowsNotificationShortcut.Create(new DesktopAppIdentity(identity, "External fixture replacement", Path.Combine(install, "Fixture.exe"), config.Deployment.Windows.Arguments), Path.GetDirectoryName(notificationLink)).Content;
    Task<int> Install() => format == "nsis" ? Run(artifact, ["/S", "/D=" + install], application)
        : Run("msiexec.exe", ["/i", artifact, "/qn", "INSTALLDIR=" + install], application);
    Task<int> Uninstall() => format == "nsis" ? Run(Path.Combine(install, "uninstall.exe"), ["/S", "_?=" + install], application)
        : Run("msiexec.exe", ["/x", artifact, "/qn"], application);
}

static async Task<int> Run(string executable, string[] arguments, string directory)
{
    using var process = ProcessRunner.Start(new() { FileName = executable, Arguments = arguments }, directory);
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
    try { await process.WaitForExitAsync(timeout.Token); }
    catch { if (!process.HasExited) process.Kill(entireProcessTree: true); throw; }
    return process.ExitCode;
}

static void Assert(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
static void Throws<T>(Action action) where T : Exception
{
    try { action(); } catch (T) { return; }
    throw new InvalidOperationException("Expected " + typeof(T).Name);
}
