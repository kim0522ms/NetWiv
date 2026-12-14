using System.Buffers.Binary;
using System.Xml.Linq;
using NetWiv.Toolchain;

internal static class DeploymentPayloadTests
{
    internal static int Run(string directory)
    {
        var payload = Path.Combine(directory, "declared payload"); Directory.CreateDirectory(payload);
        Reject<InvalidDataException>(() => DeploymentPayload.Validate(payload, "win-x64"));
        DeploymentPayload.Write(payload, "win-x64", "none");
        Assert(DeploymentPayload.Validate(payload, "win-x64").Backend == "none");
        Reject<InvalidDataException>(() => DeploymentPayload.Validate(payload, "linux-x64"));
        Reject<InvalidDataException>(() => DeploymentPayload.Write(payload, "win-x64", "macos"));
        var declaration = Path.Combine(payload, DeploymentPayload.ManifestFileName);
        var original = File.ReadAllBytes(declaration);
        var source = Path.Combine(directory, "manifest resource source"); Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, DeploymentPayload.ManifestFileName), "user resource");
        DeploymentResources.Stage(source, [DeploymentPayload.ManifestFileName], payload);
        Assert(original.SequenceEqual(File.ReadAllBytes(declaration)));
        Assert(File.ReadAllText(Path.Combine(payload, "resources", DeploymentPayload.ManifestFileName)) == "user resource");
        Console.WriteLine("PASS: deployment RID/backend identity is explicit and resources cannot overwrite it");

        var neutral = Path.Combine(directory, "white label");
        Directory.CreateDirectory(neutral);
        var executable = Path.Combine(neutral, "App.exe");
        const string revision = "0123456789abcdef0123456789abcdef01234567";
        foreach (var encoding in new[] { System.Text.Encoding.UTF8, System.Text.Encoding.Unicode, System.Text.Encoding.BigEndianUnicode,
                                        System.Text.Encoding.UTF32, new System.Text.UTF32Encoding(true, false) })
        {
            File.WriteAllBytes(executable, [.. new byte[65533], .. encoding.GetBytes("NeTwIV")]);
            Reject<InvalidDataException>(() => WhiteLabel.VerifyExecutable(executable));
            File.WriteAllBytes(executable, [.. new byte[65509], .. encoding.GetBytes("1.2.3+" + revision.ToUpperInvariant())]);
            Reject<InvalidDataException>(() => WhiteLabel.VerifyExecutable(executable, [revision]));
            WhiteLabel.VerifyExecutable(executable, [new string('a', 40)]);
        }
        File.WriteAllText(executable, "Desktop application");
        WhiteLabel.VerifyExecutable(executable);
        var config = new DesktopConfiguration { Application = new() { Name = "Sample" }, Deployment = new() { WhiteLabel = true } };
        config.Deployment.Windows.Arguments = ["--open"];
        config.Application.Integration.Protocols = ["sample"];
        var wix = DesktopBundler.RenderMsi(config, neutral, "App.exe");
        Assert(wix.Contains("[APPWEBTARGET]", StringComparison.Ordinal) && wix.Contains("[AppWebShortcutArguments]", StringComparison.Ordinal));
        Assert(!wix.Contains("NETWIVWORKDIR", StringComparison.Ordinal));
        // Only the read-only lookup for an existing branded installation may use the old key.
        var document = XDocument.Parse(wix);
        var ns = document.Root!.Name.Namespace;
        var product = document.Root.Element(ns + "Product")!;
        var upgradeCode = product.Attribute("UpgradeCode")!.Value;
        var alternate = product.Descendants(ns + "RegistrySearch").Single(e => (string?)e.Attribute("Id") == "AlternateInstallPath");
        Assert((string?)alternate.Attribute("Key") == @"Software\NetWiv\" + upgradeCode);
        var location = product.Descendants(ns + "RegistryValue").Single(e => (string?)e.Attribute("Name") == "InstallLocation");
        Assert((string?)location.Attribute("Key") == @"Software\AppWeb\" + upgradeCode);
        alternate.Remove();
        Assert(!document.ToString().Contains(@"Software\NetWiv\", StringComparison.OrdinalIgnoreCase));
        Console.WriteLine("PASS: white-label executable rejects engine names and revisions in UTF-8/16/32 across buffer boundaries");
        DeploymentPayload.Write(neutral, "win-x64", "windows", whiteLabel: true);
        Assert(DeploymentPayload.Validate(neutral, "win-x64", true).Backend == "windows");
        Reject<InvalidDataException>(() => DeploymentPayload.Validate(neutral, "linux-x64", true));
        Reject<InvalidDataException>(() => DeploymentPayload.Validate(neutral, "win-x64"));
        var hidden = Directory.CreateDirectory(Path.Combine(neutral, "nested", ".NETwiv-old"));
        Reject<InvalidDataException>(() => DeploymentPayload.Validate(neutral, "win-x64", true));
        hidden.Delete();
        File.WriteAllText(Path.Combine(source, ".app-resources.json"), "unowned");
        Reject<InvalidDataException>(() => DeploymentResources.Stage(source, [".app-resources.json"], neutral, true));
        Console.WriteLine("PASS: white-label manifests preserve RID validation and reject branded directories and reserved resources");

        var apple = Path.Combine(directory, "Apple payload"); Directory.CreateDirectory(apple);
        var library = Path.Combine(apple, "libnetwiv-apple.dylib");
        var header = new byte[32];
        BinaryPrimitives.WriteUInt32LittleEndian(header, 0xfeedfacf);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), 0x0100000c);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12), 6);
        File.WriteAllBytes(library, header);
        DeploymentPayload.Write(apple, "osx-arm64", "macos");
        Assert(DeploymentPayload.Validate(apple, "osx-arm64").Backend == "macos");
        var appleNeutral = Directory.CreateDirectory(Path.Combine(directory, "neutral apple")).FullName;
        Reject<InvalidDataException>(() => DeploymentPayload.Write(appleNeutral, "osx-arm64", "macos", true));
        File.Copy(library, Path.Combine(appleNeutral, "libdesktop-apple.dylib"));
        DeploymentPayload.Write(appleNeutral, "osx-arm64", "macos", true);
        Assert(DeploymentPayload.Validate(appleNeutral, "osx-arm64", true).Backend == "macos");
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), 0x01000007); // x64 is not an official Apple payload.
        File.WriteAllBytes(library, header);
        Reject<InvalidDataException>(() => DeploymentPayload.Validate(apple, "osx-arm64"));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), 0x0100000c);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12), 2); // An executable is not a dylib.
        File.WriteAllBytes(library, header);
        Reject<InvalidDataException>(() => DeploymentPayload.Validate(apple, "osx-arm64"));
        File.WriteAllBytes(library, [0xcf, 0xfa, 0xed, 0xfe]);
        Reject<InvalidDataException>(() => DeploymentPayload.Validate(apple, "osx-arm64"));
        File.Delete(library);
        Reject<InvalidDataException>(() => DeploymentPayload.Validate(apple, "osx-arm64"));
        DeploymentPayload.Write(apple, "osx-arm64", "none");
        Assert(DeploymentPayload.Validate(apple, "osx-arm64").Backend == "none");
        Console.WriteLine("PASS: synthetic Apple headers reject missing, truncated, x64 and executable shims; generic console remains valid");

        File.WriteAllText(declaration, "{\"schemaVersion\":2,\"runtimeIdentifier\":\"win-x64\",\"backend\":\"none\"}");
        Reject<InvalidDataException>(() => DeploymentPayload.Validate(payload, "win-x64"));
        File.WriteAllText(declaration, "unrelated user output");
        Reject<System.Text.Json.JsonException>(() => DeploymentPayload.Write(payload, "win-x64", "none"));
        Assert(File.ReadAllText(declaration) == "unrelated user output");
        Assert(!Directory.EnumerateFiles(payload, DeploymentPayload.ManifestFileName + ".*.tmp").Any());
        Console.WriteLine("PASS: reserved deployment metadata rejects incompatible schema and unrelated output without truncation");
        return 5;
    }

    private static void Assert(bool value) { if (!value) throw new InvalidOperationException("Deployment payload assertion failed."); }
    private static void Reject<T>(Action action) where T : Exception
    { try { action(); } catch (T) { return; } throw new InvalidOperationException("Expected " + typeof(T).Name); }
}
