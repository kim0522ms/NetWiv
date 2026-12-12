using NetWiv.Toolchain;

internal static class DeploymentResourceTests
{
    public static int Run(string directory)
    {
        var application = Path.Combine(directory, "resource application");
        var source = Path.Combine(application, "tools", "helper");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        File.WriteAllText(source, "first");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(source, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var publish = Path.Combine(directory, "resource publish");
        var resources = Path.Combine(publish, "resources");
        Directory.CreateDirectory(resources);
        File.WriteAllText(Path.Combine(publish, "App.dll"), "application output");
        File.WriteAllText(Path.Combine(resources, "unrelated.txt"), "preserve");
        DeploymentResources.Stage(application, ["tools/helper"], publish);
        var staged = Path.Combine(resources, "tools", "helper");
        Assert(File.ReadAllText(staged) == "first");
        if (!OperatingSystem.IsWindows()) Assert(File.GetUnixFileMode(staged) == File.GetUnixFileMode(source));
        File.WriteAllText(source, "updated");
        DeploymentResources.Stage(application, ["tools/helper"], publish);
        Assert(File.ReadAllText(staged) == "updated");
        DeploymentResources.Stage(application, [], publish);
        Assert(!File.Exists(staged) && File.ReadAllText(Path.Combine(resources, "unrelated.txt")) == "preserve");
        Assert(File.ReadAllText(Path.Combine(publish, "App.dll")) == "application output");
        Console.WriteLine(OperatingSystem.IsWindows() ? "PASS: resource declarations preserve nested paths and unrelated output" : "PASS: resource declarations preserve nested paths, Unix modes and unrelated output");

        Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
        File.WriteAllText(staged, "unowned");
        Reject<IOException>(() => DeploymentResources.Stage(application, ["tools/helper"], publish));
        Assert(File.ReadAllText(staged) == "unowned");
        Reject<InvalidDataException>(() => DeploymentResources.Validate(application, ["tools/helper", "tools/HELPER"]));
        Reject<InvalidDataException>(() => DeploymentResources.Validate(application, ["../outside"]));
        File.Delete(staged);
        DeploymentResources.Stage(application, ["tools/helper"], publish);
        File.WriteAllText(staged, "edited outside build");
        Reject<IOException>(() => DeploymentResources.Stage(application, [], publish));
        Assert(File.ReadAllText(staged) == "edited outside build");
        File.WriteAllText(Path.Combine(resources, ".netwiv-resources.json"), "{\"schemaVersion\":1,\"files\":[{\"path\":\"../../App.dll\",\"sha256\":\"" + new string('0', 64) + "\"}]}");
        Reject<InvalidDataException>(() => DeploymentResources.Stage(application, [], publish));
        Assert(File.ReadAllText(Path.Combine(publish, "App.dll")) == "application output");
        Console.WriteLine("PASS: resource collisions, edited ownership and traversal fail without overwriting user files");

        var retryPublish = Path.Combine(directory, "retry resource publish");
        Directory.CreateDirectory(Path.Combine(application, "z"));
        File.WriteAllText(Path.Combine(application, "z", "helper"), "second old");
        DeploymentResources.Stage(application, ["tools/helper", "z/helper"], retryPublish);
        var firstTarget = Path.Combine(retryPublish, "resources", "tools", "helper");
        var secondTarget = Path.Combine(retryPublish, "resources", "z", "helper");
        var ownership = Path.Combine(retryPublish, "resources", ".netwiv-resources.json");
        var previousManifest = File.ReadAllBytes(ownership);
        File.WriteAllText(source, "first new");
        File.WriteAllText(Path.Combine(application, "z", "helper"), "second new");
        File.Delete(secondTarget); Directory.Delete(Path.GetDirectoryName(secondTarget)!);
        File.WriteAllText(Path.GetDirectoryName(secondTarget)!, "parent collision");
        Reject<IOException>(() => DeploymentResources.Stage(application, ["tools/helper", "z/helper"], retryPublish));
        Assert(File.ReadAllText(firstTarget) == "updated" && previousManifest.SequenceEqual(File.ReadAllBytes(ownership)));
        File.Delete(Path.GetDirectoryName(secondTarget)!); Directory.CreateDirectory(Path.GetDirectoryName(secondTarget)!);
        File.WriteAllText(secondTarget, "second old");
        if (OperatingSystem.IsWindows())
        {
            using (File.Open(secondTarget, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                RejectFileFailure(() => DeploymentResources.Stage(application, ["tools/helper", "z/helper"], retryPublish));
                Assert(File.ReadAllText(firstTarget) == "updated" && previousManifest.SequenceEqual(File.ReadAllBytes(ownership)));
            }
            using (File.Open(Path.Combine(application, "z", "helper"), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Reject<IOException>(() => DeploymentResources.Stage(application, ["tools/helper", "z/helper"], retryPublish));
                Assert(File.ReadAllText(firstTarget) == "updated" && previousManifest.SequenceEqual(File.ReadAllBytes(ownership)));
            }
        }
        DeploymentResources.Stage(application, ["tools/helper", "z/helper"], retryPublish);
        Assert(File.ReadAllText(firstTarget) == "first new" && File.ReadAllText(secondTarget) == "second new");
        Assert(!Directory.EnumerateDirectories(retryPublish, ".netwiv-resource-staging-*").Any());
        Console.WriteLine(OperatingSystem.IsWindows() ? "PASS: later resource failure rolls back files and ownership; source/output retries succeed" : "PASS: resource parent collision leaves previous output retryable");

        if (!OperatingSystem.IsWindows())
        {
            var linked = Path.Combine(directory, "linked resource publish");
            Directory.CreateSymbolicLink(linked, publish);
            Reject<InvalidDataException>(() => DeploymentResources.Stage(application, ["tools/helper"], linked));
            var sourceLink = Path.Combine(application, "tools", "linked-helper");
            File.CreateSymbolicLink(sourceLink, source);
            Reject<InvalidDataException>(() => DeploymentResources.Validate(application, ["tools/linked-helper"]));
            Console.WriteLine("PASS: resource source and output links are rejected on Unix");
        }
        else Console.WriteLine("SKIP: Unix resource links require Unix");

        foreach (var integration in new ApplicationIntegration[]
        {
            new() { Protocols = ["https"] }, new() { Protocols = ["file"] },
            new() { FileAssociations = [new() { Extension = ".ABC", MimeType = "application/x-example" }] },
            new() { FileAssociations = [new() { Extension = ".abc", MimeType = "application/x-example" }, new() { Extension = ".abc", MimeType = "text/plain" }] },
            new() { Autostart = new() { Arguments = [new string('a', 8193)] } }
        }) Reject<InvalidDataException>(() => new ApplicationIdentity { Integration = integration }.Validate(application));
        new ApplicationIdentity { Integration = new() { Protocols = ["example+app"], FileAssociations = [new() { Extension = ".abc", MimeType = "application/x-example", Description = "Example document" }], Autostart = new() { Arguments = ["", "two words"] } } }.Validate(application);
        Console.WriteLine("PASS: toolchain integration declarations match runtime ownership restrictions");
        return OperatingSystem.IsWindows() ? 4 : 5;
    }

    private static void Assert(bool value) { if (!value) throw new InvalidOperationException("Resource staging assertion failed."); }
    private static void Reject<T>(Action action) where T : Exception
    { try { action(); } catch (T) { return; } throw new InvalidOperationException("Expected " + typeof(T).Name); }
    private static void RejectFileFailure(Action action)
    { try { action(); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return; } throw new InvalidOperationException("Expected a filesystem sharing failure."); }
}
