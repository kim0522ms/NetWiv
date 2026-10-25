using System.Buffers.Binary;
using System.Text;

namespace NetWiv.Toolchain;

public static class IconBuilder
{
    public static async Task GenerateAsync(string inputFile, string outputDirectory, CancellationToken cancellation = default)
    {
        var input = Path.GetFullPath(inputFile); var output = Path.GetFullPath(outputDirectory);
        using (var stream = File.OpenRead(input))
        {
            var header = new byte[8];
            if (stream.Read(header) != 8 || !header.SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
                throw new InvalidDataException("Desktop icon conversion requires a PNG source.");
        }
        var names = OperatingSystem.IsWindows() ? new[] { "magick.exe", "magick" } : ["magick"];
        var tool = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .SelectMany(directory => names.Select(name => Path.Combine(directory.Trim('"'), name))).FirstOrDefault(File.Exists)
            ?? throw new NotSupportedException("Desktop icon conversion requires ImageMagick 'magick' on PATH. No files were created.");
        var sizes = new[] { 16, 32, 48, 64, 128, 256, 512, 1024 };
        var outputs = sizes.Select(size => size + "x" + size + ".png").Concat(["application.ico", "application.icns"]).ToArray();
        foreach (var name in outputs)
            if (File.Exists(Path.Combine(output, name))) throw new IOException("Refusing to overwrite an existing generated icon.");
        Directory.CreateDirectory(output);
        var work = Path.Combine(output, ".netwiv-icon-staging-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(work);
        try
        {
            foreach (var size in sizes)
            {
                await ProcessRunner.RunAsync(new() { FileName = tool, Arguments = [input, "-auto-orient", "-strip", "-resize", size + "x" + size,
                    "-gravity", "center", "-background", "none", "-extent", size + "x" + size, Path.Combine(work, size + "x" + size + ".png")] }, work, cancellation).ConfigureAwait(false);
            }
            await ProcessRunner.RunAsync(new() { FileName = tool, Arguments = [..sizes.Where(size => size <= 256).Select(size => Path.Combine(work, size + "x" + size + ".png")), Path.Combine(work, "application.ico")] }, work, cancellation).ConfigureAwait(false);
            WriteIcns(work, Path.Combine(work, "application.icns"));
            foreach (var name in outputs) File.Move(Path.Combine(work, name), Path.Combine(output, name));
        }
        finally
        {
            if (Path.GetDirectoryName(work) != output || !Path.GetFileName(work).StartsWith(".netwiv-icon-staging-", StringComparison.Ordinal)) throw new InvalidOperationException("Unexpected icon staging path.");
            Directory.Delete(work, recursive: true);
        }
    }

    private static void WriteIcns(string directory, string output)
    {
        var entries = new[] { (16, "icp4"), (32, "icp5"), (64, "icp6"), (128, "ic07"), (256, "ic08"), (512, "ic09"), (1024, "ic10") };
        var chunks = entries.Select(entry => (Type: entry.Item2, Bytes: File.ReadAllBytes(Path.Combine(directory, entry.Item1 + "x" + entry.Item1 + ".png")))).ToArray();
        using var stream = File.Create(output);
        stream.Write(Encoding.ASCII.GetBytes("icns")); WriteLength(checked(8 + chunks.Sum(chunk => checked(chunk.Bytes.Length + 8))));
        foreach (var chunk in chunks) { stream.Write(Encoding.ASCII.GetBytes(chunk.Type)); WriteLength(checked(chunk.Bytes.Length + 8)); stream.Write(chunk.Bytes); }
        void WriteLength(int length) { Span<byte> bytes = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(bytes, length); stream.Write(bytes); }
    }
}
