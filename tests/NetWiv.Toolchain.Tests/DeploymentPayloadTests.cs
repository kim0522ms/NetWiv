using System.Buffers.Binary;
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

        var apple = Path.Combine(directory, "Apple payload"); Directory.CreateDirectory(apple);
        var library = Path.Combine(apple, "libnetwiv-apple.dylib");
        var header = new byte[32];
        BinaryPrimitives.WriteUInt32LittleEndian(header, 0xfeedfacf);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), 0x0100000c);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12), 6);
        File.WriteAllBytes(library, header);
        DeploymentPayload.Write(apple, "osx-arm64", "macos");
        Assert(DeploymentPayload.Validate(apple, "osx-arm64").Backend == "macos");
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
        return 3;
    }

    private static void Assert(bool value) { if (!value) throw new InvalidOperationException("Deployment payload assertion failed."); }
    private static void Reject<T>(Action action) where T : Exception
    { try { action(); } catch (T) { return; } throw new InvalidOperationException("Expected " + typeof(T).Name); }
}
