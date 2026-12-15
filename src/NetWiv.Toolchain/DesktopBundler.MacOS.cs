using System.Buffers.Binary;
using System.Diagnostics;
using System.Xml.Linq;

namespace NetWiv.Toolchain;

public static partial class DesktopBundler
{
    internal static async Task VerifyDmgAsync(string tool, string image, string directory, CancellationToken cancellation)
    {
        if (await VerifyAsync(image, allowContention: true).ConfigureAwait(false)) return;

        // A process can hold an exclusive advisory lock on the image even after create exits.
        // Verify an independent file and promote only the bytes that passed verification.
        var copy = Path.Combine(directory, $".verify-{Guid.NewGuid():N}.dmg");
        try
        {
            if (OperatingSystem.IsMacOS())
                await Run("/bin/cp", ["-c", image, copy], directory, cancellation).ConfigureAwait(false);
            else
                File.Copy(image, copy);
            await VerifyAsync(copy, allowContention: false).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            File.Move(copy, image, overwrite: true);
        }
        finally { File.Delete(copy); }

        async Task<bool> VerifyAsync(string path, bool allowContention)
        {
            var start = new ProcessStartInfo(tool) { WorkingDirectory = directory, UseShellExecute = false,
                RedirectStandardError = true, ArgumentList = { "verify", path } };
            cancellation.ThrowIfCancellationRequested();
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start hdiutil.");
            using var registration = cancellation.Register(() => ProcessRunner.Stop(process));
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().ConfigureAwait(false);
            var message = await error.ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            if (process.ExitCode == 0) return true;
            if (allowContention && message.Contains("hdiutil: verify failed - Resource temporarily unavailable", StringComparison.Ordinal))
                return false;
            throw new InvalidOperationException($"hdiutil verify failed with code {process.ExitCode}. {message.Trim()}");
        }
    }

    private static async Task<string> BuildMacAsync(DesktopConfiguration config, string directory, string payload, string binary, string work, string format, bool noSign, CancellationToken cancellation)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("Apple bundles must be built on macOS.");
        var app = Path.Combine(work, config.Application.ExecutableName + ".app");
        var contents = Path.Combine(app, "Contents"); var executables = Path.Combine(contents, "MacOS"); var resources = Path.Combine(contents, "Resources");
        Directory.CreateDirectory(executables); Directory.CreateDirectory(resources);
        foreach (var entry in AssetPipeline.Inspect(payload).Assets)
        {
            // NativeAOT's separate debug-symbol bundles are not distributable executable code.
            var separator = entry.Key.IndexOf('/');
            if (separator >= 0 && entry.Key[..separator].EndsWith(".dSYM", StringComparison.OrdinalIgnoreCase)) continue;
            var original = DesktopConfiguration.ResolveChild(payload, entry.Key);
            var ownedData = entry.Key.StartsWith("wwwroot/", StringComparison.Ordinal) || entry.Key.StartsWith("resources/", StringComparison.Ordinal);
            var nativeCode = !ownedData && IsMachO(original);
            var target = DesktopConfiguration.ResolveChild(nativeCode ? executables : resources, entry.Key);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(original, target);
            File.SetUnixFileMode(target, File.GetUnixFileMode(original));
            // The apphost resolves its managed entry assembly to Resources, then probes native
            // runtime siblings there. Seal relative aliases while keeping each physical file once.
            var aliasRoot = nativeCode ? resources : separator < 0 &&
                (entry.Key.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || entry.Key.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase) ||
                 entry.Key.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase)) ? executables : null;
            if (aliasRoot is not null)
            {
                var alias = DesktopConfiguration.ResolveChild(aliasRoot, entry.Key);
                Directory.CreateDirectory(Path.GetDirectoryName(alias)!);
                File.CreateSymbolicLink(alias, Path.GetRelativePath(Path.GetDirectoryName(alias)!, target));
            }
        }
        var plist = CreateMacInfoPlist(config, binary);
        if (config.Application.MacOSIcon is not null)
        {
            File.Copy(DesktopConfiguration.ResolveChild(directory, config.Application.MacOSIcon), Path.Combine(resources, "application.icns"));
            var dict = plist.Root!.Element("dict")!; dict.Add(new XElement("key", "CFBundleIconFile"), new XElement("string", "application.icns"));
        }
        plist.Save(Path.Combine(contents, "Info.plist"));
        var identity = noSign ? "-" : config.Deployment.MacOS.SigningIdentity ?? "-";
        var entitlements = noSign || config.Deployment.MacOS.Entitlements is null ? null : DesktopConfiguration.ResolveChild(directory, config.Deployment.MacOS.Entitlements);
        // Sign inner Mach-O code first and the complete sealed app last. Payload bytes are final before signing.
        var main = Path.Combine(executables, binary);
        foreach (var file in Directory.EnumerateFiles(app, "*", SearchOption.AllDirectories).OrderBy(path => path == main).ThenByDescending(path => path.Length))
            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0 && IsMachO(file))
            {
                // A vendor's inconsistent CMS timestamps can make even --force fail.
                // Only strip the staged copy immediately before applying our own signature.
                await Run(RequireTool("codesign"), ["--remove-signature", file], work, cancellation).ConfigureAwait(false);
                await SignMac(file, identity, file == main ? entitlements : null, work, cancellation).ConfigureAwait(false);
            }
        await SignMac(app, identity, entitlements, work, cancellation).ConfigureAwait(false);
        await Run(RequireTool("codesign"), ["--verify", "--deep", "--strict", app], work, cancellation).ConfigureAwait(false);
        if (format == "app") return app;
        var image = Path.Combine(work, "image"); Directory.CreateDirectory(image);
        await Run(RequireTool("ditto"), [app, Path.Combine(image, Path.GetFileName(app))], work, cancellation).ConfigureAwait(false);
        Directory.CreateSymbolicLink(Path.Combine(image, "Applications"), "/Applications");
        var output = Path.Combine(work, config.Application.ExecutableName + "-" + Version(config) + "-arm64.dmg");
        await Run(RequireTool("hdiutil"), ["create", "-ov", "-format", "UDZO", "-volname", Product(config), "-srcfolder", image, output], work, cancellation).ConfigureAwait(false);
        await VerifyDmgAsync(RequireTool("hdiutil"), output, work, cancellation).ConfigureAwait(false);
        return RequireArtifact(output);
    }

    public static XDocument CreateMacInfoPlist(DesktopConfiguration config, string executable)
    {
        var identity = config.Application;
        var values = new Dictionary<string, string>
        {
            ["CFBundleExecutable"] = executable, ["CFBundleIdentifier"] = identity.Identifier,
            ["CFBundleName"] = identity.Name, ["CFBundleDisplayName"] = identity.Name, ["CFBundlePackageType"] = "APPL",
            ["CFBundleShortVersionString"] = identity.Version, ["CFBundleVersion"] = identity.Version,
            ["LSMinimumSystemVersion"] = config.Deployment.MacOS.MinimumSystemVersion
        };
        var dictionary = new XElement("dict", values.SelectMany(pair => new[] { new XElement("key", pair.Key), new XElement("string", pair.Value) }));
        dictionary.Add(new XElement("key", "NSHighResolutionCapable"), new XElement("true"));
        if (identity.Integration.Protocols.Length > 0)
            dictionary.Add(new XElement("key", "CFBundleURLTypes"), new XElement("array", new XElement("dict",
                new XElement("key", "CFBundleURLName"), new XElement("string", identity.Identifier),
                new XElement("key", "CFBundleTypeRole"), new XElement("string", "Editor"),
                new XElement("key", "CFBundleURLSchemes"), new XElement("array", identity.Integration.Protocols.Select(scheme => new XElement("string", scheme))))));
        if (identity.Integration.FileAssociations.Length > 0)
            dictionary.Add(new XElement("key", "CFBundleDocumentTypes"), new XElement("array", identity.Integration.FileAssociations.Select(association =>
                new XElement("dict", new XElement("key", "CFBundleTypeName"), new XElement("string", association.Description ?? association.Extension),
                    new XElement("key", "CFBundleTypeRole"), new XElement("string", "Editor"), new XElement("key", "LSHandlerRank"), new XElement("string", "Alternate"),
                    new XElement("key", "CFBundleTypeExtensions"), new XElement("array", new XElement("string", association.Extension[1..])),
                    new XElement("key", "CFBundleTypeMIMETypes"), new XElement("array", new XElement("string", association.MimeType))))));
        return new XDocument(new XDeclaration("1.0", "UTF-8", null), new XDocumentType("plist", "-//Apple//DTD PLIST 1.0//EN", "http://www.apple.com/DTDs/PropertyList-1.0.dtd", null),
            new XElement("plist", new XAttribute("version", "1.0"), dictionary));
    }

    private static Task SignMac(string path, string identity, string? entitlements, string directory, CancellationToken cancellation)
    {
        var arguments = new List<string> { "--force", "--sign", identity };
        if (identity != "-") arguments.AddRange(["--timestamp", "--options", "runtime"]);
        if (entitlements is not null) arguments.AddRange(["--entitlements", entitlements]);
        arguments.Add(path);
        return Run(RequireTool("codesign"), arguments.ToArray(), directory, cancellation);
    }

    // A bounded structural classification, not an ABI or complete load-command verifier.
    // CAFEBABE also identifies Java class files, and MH_OBJECT/dSYM are not runtime code.
    internal static bool IsMachO(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length < 8) return false;
        Span<byte> header = stackalloc byte[8]; stream.ReadExactly(header);
        var magic = BinaryPrimitives.ReadUInt32BigEndian(header);
        if (magic is 0xfeedface or 0xcefaedfe or 0xfeedfacf or 0xcffaedfe)
            return Thin(0, stream.Length, out _, out _);
        var fat64 = magic is 0xcafebabf or 0xbfbafeca;
        if (!fat64 && magic is not (0xcafebabe or 0xbebafeca)) return false;
        var little = magic is 0xbebafeca or 0xbfbafeca;
        var count = Read32(header[4..], little);
        var recordSize = fat64 ? 32 : 20;
        if (count is 0 or > 64 || 8L + (long)count * recordSize > stream.Length) return false;
        var tableEnd = 8UL + (ulong)count * (uint)recordSize;
        var ranges = new List<(ulong Start, ulong End)>((int)count);
        var architectures = new HashSet<(uint Cpu, uint Subtype)>();
        Span<byte> record = stackalloc byte[32];
        for (var index = 0; index < count; index++)
        {
            stream.Position = 8L + (long)index * recordSize;
            stream.ReadExactly(record[..recordSize]);
            var cpu = Read32(record, little); var subtype = Read32(record[4..], little);
            var offset = fat64 ? Read64(record[8..], little) : Read32(record[8..], little);
            var length = fat64 ? Read64(record[16..], little) : Read32(record[12..], little);
            var alignment = Read32(record[(fat64 ? 24 : 16)..], little);
            if (offset < tableEnd || offset > (ulong)stream.Length || length > (ulong)stream.Length - offset ||
                alignment >= 63 || offset % (1UL << (int)alignment) != 0 ||
                (fat64 && Read32(record[28..], little) != 0) || !architectures.Add((cpu, subtype))) return false;
            if (ranges.Any(range => offset < range.End && offset + length > range.Start) ||
                !Thin((long)offset, (long)length, out var innerCpu, out var innerSubtype) || cpu != innerCpu || subtype != innerSubtype) return false;
            ranges.Add((offset, offset + length));
        }
        return true;

        bool Thin(long offset, long length, out uint cpu, out uint subtype)
        {
            cpu = subtype = 0;
            if (length < 32) return false;
            Span<byte> image = stackalloc byte[32];
            stream.Position = offset; stream.ReadExactly(image);
            var signature = BinaryPrimitives.ReadUInt32BigEndian(image);
            var wide = signature is 0xfeedfacf or 0xcffaedfe;
            if (!wide && signature is not (0xfeedface or 0xcefaedfe)) return false;
            var littleEndian = signature is 0xcefaedfe or 0xcffaedfe;
            cpu = Read32(image[4..], littleEndian); subtype = Read32(image[8..], littleEndian);
            var family = cpu & 0x00ffffff;
            if (family is not (7 or 12 or 18) || (cpu >> 24) != (wide ? 1u : 0u)) return false;
            if (Read32(image[12..], littleEndian) is not (2 or 6 or 8)) return false;
            var commands = Read32(image[16..], littleEndian); var commandBytes = Read32(image[20..], littleEndian);
            return commands > 0 && commands <= commandBytes / 8 && commandBytes <= length - (wide ? 32 : 28) &&
                (!wide || Read32(image[28..], littleEndian) == 0);
        }
        static uint Read32(ReadOnlySpan<byte> bytes, bool littleEndian) => littleEndian ? BinaryPrimitives.ReadUInt32LittleEndian(bytes) : BinaryPrimitives.ReadUInt32BigEndian(bytes);
        static ulong Read64(ReadOnlySpan<byte> bytes, bool littleEndian) => littleEndian ? BinaryPrimitives.ReadUInt64LittleEndian(bytes) : BinaryPrimitives.ReadUInt64BigEndian(bytes);
    }
}
