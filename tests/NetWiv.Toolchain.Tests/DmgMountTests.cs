using System.Diagnostics;
using System.Xml.Linq;
using NetWiv.Toolchain;

internal static class DmgMountTests
{
    // An unmounted APFS volume can disappear before its backing disk is ejected.
    // Resolve only the fixture image. Disk numbers and mount points can be reused.
    internal static Task DetachAsync(string image, CancellationToken token) =>
        DetachAsync(image, RunAsync, () => Task.Delay(100, token), token);

    private static async Task DetachAsync(string image,
        Func<string[], CancellationToken, Task<(int Code, string Output)>> run, Func<Task> poll, CancellationToken token)
    {
        async Task<string?> Attached()
        {
            token.ThrowIfCancellationRequested();
            var info = await run(["info", "-plist"], token);
            if (info.Code != 0) throw new InvalidOperationException($"hdiutil info failed with code {info.Code}.");
            var root = XDocument.Parse(info.Output).Root?.Element("dict");
            var images = Value(root, "images");
            if (images?.Name != "array") throw new InvalidDataException("Missing hdiutil image inventory.");
            var entry = images.Elements("dict").SingleOrDefault(item => Value(item, "image-path")?.Value == image);
            if (entry is null) return null;
            var disks = Value(entry, "system-entities")?.Elements("dict")
                .Where(item => Value(item, "dev-entry")?.Value is string path && path.StartsWith("/dev/disk", StringComparison.Ordinal)
                    && path.Length > 9 && path.Skip(9).All(char.IsAsciiDigit)).ToArray() ?? [];
            var disk = disks.Length == 1 ? disks[0] : disks.SingleOrDefault(item =>
                Value(item, "content-hint")?.Value is "GUID_partition_scheme" or "Apple_partition_scheme" or "FDisk_partition_scheme");
            return Value(disk, "dev-entry")?.Value ?? throw new InvalidDataException("Cannot identify the DMG backing disk.");
        }

        string? device = null;
        var accepted = false;
        while (await Attached() is { } current)
        {
            device ??= current;
            if (current != device) throw new InvalidOperationException("The DMG backing disk changed during cleanup.");
            if (accepted)
            {
                await poll();
                continue;
            }
            var result = await run(["detach", device], token);
            if (result.Code is not (0 or 16))
                throw new InvalidOperationException($"hdiutil detach failed with code {result.Code}.");
            // EBUSY can mean the volume was unmounted but the disk remains.
            // After success only observe, never issue another detach.
            accepted = result.Code == 0;
            if (!accepted) await poll();
        }

        static XElement? Value(XElement? dict, string name) =>
            dict?.Elements("key").SingleOrDefault(key => key.Value == name)?.NextNode as XElement;
    }

    private static async Task<(int, string)> RunAsync(string[] arguments, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo("/usr/bin/hdiutil") { UseShellExecute = false, RedirectStandardOutput = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start hdiutil.");
        using var registration = token.Register(() => ProcessRunner.Stop(process));
        var output = process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        token.ThrowIfCancellationRequested();
        return (process.ExitCode, await output);
    }

    internal static async Task CheckAsync()
    {
        const string image = "/tmp/fixture.dmg";
        const string mounted = """
            <dict><key>image-path</key><string>/tmp/fixture.dmg</string><key>system-entities</key><array>
            <dict><key>dev-entry</key><string>/dev/disk8s1</string><key>mount-point</key><string>/tmp/mount</string></dict>
            <dict><key>dev-entry</key><string>/dev/disk8</string></dict>
            <dict><key>dev-entry</key><string>/dev/disk7</string><key>content-hint</key><string>GUID_partition_scheme</string></dict>
            </array></dict>
            """;
        var unmounted = mounted.Replace("<key>mount-point</key><string>/tmp/mount</string>", "");
        var gone = mounted.Replace("fixture.dmg", "fixture.dmg.other");
        await Scenario([mounted, gone], [16]);
        await Scenario([mounted, unmounted, gone], [16, 0]);
        await Scenario([mounted, unmounted, gone], [0]);
        await Scenario([gone], []);
        await Reject([mounted], [1], "detach failed with code 1.");
        await Reject([mounted, unmounted.Replace("disk7", "disk9")], [16], "backing disk changed");

        static async Task Reject(string[] states, int[] exits, string expected)
        {
            try { await Scenario(states, exits); }
            catch (InvalidOperationException error) when (error.Message.Contains(expected)) { return; }
            throw new Exception($"Expected DMG cleanup failure containing '{expected}'.");
        }

        static async Task Scenario(string[] states, int[] exits)
        {
            var info = new Queue<string>(states);
            var detach = new Queue<int>(exits);
            await DetachAsync(image, (args, _) => Task.FromResult(args switch
            {
                ["info", "-plist"] => (0, "<plist><dict><key>images</key><array>" + info.Dequeue() + "</array></dict></plist>"),
                ["detach", "/dev/disk7"] => (detach.Dequeue(), ""),
                _ => throw new Exception("Unexpected hdiutil command or disk.")
            }), () => Task.CompletedTask, default);
            if (info.Count != 0 || detach.Count != 0) throw new Exception("DMG cleanup stopped before ejection.");
        }
    }
}
