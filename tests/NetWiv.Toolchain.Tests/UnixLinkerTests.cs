using NetWiv.Toolchain;
using System.IO.Compression;
using System.Security;

internal static class UnixLinkerTests
{
    internal static async Task<int> RunAsync(string directory, string? packageFeed, string packageVersion)
    {
        string[] libraries = ["/cache/two words/lib.a", "/cache/it's $literal`text`;%.a", "/cache/%3B/%24/line\nbreak.a", "/cache/literal\\name.a"];
        string[] arguments = ["-fuse-ld=lld", libraries[0], "-Wl,--as-needed", libraries[1], "-lpthread", libraries[2], libraries[0], "-Wl," + libraries[0], libraries[3]];
        var rewritten = UnixNativeLinkerArguments.Rewrite(arguments, libraries);
        string[] expected = [arguments[0], "'/cache/two words/lib.a'", arguments[2], "'/cache/it'\"'\"'s $literal`text`;%.a'", arguments[4], "'/cache/%3B/%24/line\nbreak.a'", "'/cache/two words/lib.a'", arguments[7], "'/cache/literal\\name.a'"];
        if (!rewritten.SequenceEqual(expected)) throw new InvalidOperationException("Native linker quoting changed argument order or unrelated linker flags.");
        if (!UnixNativeLinkerArguments.Rewrite(rewritten, libraries).SequenceEqual(rewritten))
            throw new InvalidOperationException("Already quoted linker paths must remain unchanged.");
        if (!OperatingSystem.IsWindows())
        {
            var output = Path.Combine(directory, "native linker arguments.bin");
            // Use printf with NUL delimiters so even newline-containing names are checked byte for byte.
            var command = "printf '%s\\0' " + string.Join(" ", libraries.Select(UnixNativeLinkerArguments.Quote)) + " > " + UnixNativeLinkerArguments.Quote(output);
            await ProcessRunner.RunAsync(new() { FileName = "/bin/sh", Arguments = ["-c", command] }, directory, default);
            if (!File.ReadAllText(output).Split('\0').SequenceEqual(libraries.Append("")))
                throw new InvalidOperationException("Unix shell did not preserve literal native library argument bytes.");
            if (packageFeed is not null) await RunTaskAsync(directory, packageFeed, packageVersion, libraries);
        }
        Console.WriteLine("PASS: Unix native linker quoting preserves argument order and literal paths");
        return 1;
    }

    private static async Task RunTaskAsync(string directory, string packageFeed, string packageVersion, string[] libraries)
    {
        var root = Path.Combine(directory, "real SDK linker task"); Directory.CreateDirectory(root);
        var package = Directory.EnumerateFiles(packageFeed, "*.nupkg").Single(path =>
            Path.GetFileName(path).Equals("NetWiv.Desktop.Sdk." + packageVersion + ".nupkg", StringComparison.OrdinalIgnoreCase));
        using (var archive = ZipFile.OpenRead(package))
            foreach (var name in new[] { "tools/net8.0/NetWiv.Desktop.Sdk.dll", "buildTransitive/NetWiv.Desktop.Sdk.targets" })
            {
                var destination = Path.Combine(root, name); Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                archive.GetEntry(name)!.ExtractToFile(destination);
            }
        var output = Path.Combine(root, "arguments.bin");
        var metadata = Path.Combine(root, "metadata.txt");
        string[] original = ["-first", libraries[0], "-middle", libraries[1], libraries[2], libraries[3], "'unchanged %24; value'"];
        var items = string.Concat(libraries.Select(value => "<NativeLibrary Include=\"" + Item(value) + "\"/>")) +
            string.Concat(original.Select((value, index) => "<LinkerArg Include=\"" + Item(value) + "\"><Order>" + index + "</Order></LinkerArg>"));
        var command = "printf '%s\\0' @(LinkerArg, ' ') > " + UnixNativeLinkerArguments.Quote(output);
        File.WriteAllText(Path.Combine(root, "fixture.proj"), "<Project><PropertyGroup><PublishAot>true</PublishAot></PropertyGroup><Import Project=\"" +
            SecurityElement.Escape(Path.Combine(root, "buildTransitive", "NetWiv.Desktop.Sdk.targets")) + "\"/><Target Name=\"Populate\"><ItemGroup>" + items +
            "</ItemGroup></Target><Target Name=\"LinkNative\" DependsOnTargets=\"Populate\"/><Target Name=\"Verify\" DependsOnTargets=\"LinkNative\"><WriteLinesToFile File=\"" + SecurityElement.Escape(metadata) +
            "\" Lines=\"@(LinkerArg->'%(Order)')\" Overwrite=\"true\"/><Exec Command=\"" + SecurityElement.Escape(command) + "\"/></Target></Project>");
        await ConsumerProcess.RunAsync(new() { FileName = "dotnet", Arguments = ["msbuild", "fixture.proj", "--disable-build-servers", "-t:Verify", "-m:1", "-nologo"] }, root, default);
        string[] expected = ["-first", libraries[0], "-middle", libraries[1], libraries[2], libraries[3], "unchanged %24; value", ""];
        if (!File.ReadAllText(output).Split('\0').SequenceEqual(expected) || !File.ReadAllLines(metadata).SequenceEqual(Enumerable.Range(0, original.Length).Select(index => index.ToString())))
            throw new InvalidOperationException("The real SDK task/target changed native argument bytes, item order or metadata.");
        Console.WriteLine("PASS: packed SDK MSBuild target preserves literal shell paths and item metadata");

        static string Item(string value) => SecurityElement.Escape(UnixNativeLinkerArguments.EscapeMsBuild(value))!
            .Replace("\r", "&#xD;", StringComparison.Ordinal).Replace("\n", "&#xA;", StringComparison.Ordinal).Replace("\t", "&#x9;", StringComparison.Ordinal);
    }
}
