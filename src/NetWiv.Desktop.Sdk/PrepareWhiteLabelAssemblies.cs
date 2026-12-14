using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;
using NetWiv.Toolchain;

namespace NetWiv.Desktop.Sdk;

/// <summary>Specialize references and definitions together before native compilation or bundling.</summary>
public sealed class PrepareWhiteLabelAssemblies : Microsoft.Build.Utilities.Task
{
    [Required] public string OutputDirectory { get; set; } = "";
    [Required] public ITaskItem[] Inputs { get; set; } = [];
    public bool Bundle { get; set; }
    [Output] public ITaskItem[] Outputs { get; private set; } = [];

    public override bool Execute()
    {
        try
        {
            Directory.CreateDirectory(OutputDirectory);
            Outputs = Inputs.Select(Prepare).ToArray();
            var identities = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < Outputs.Length; i++)
            {
                var key = Bundle ? Outputs[i].GetMetadata("RelativePath") : Path.GetFileName(Outputs[i].ItemSpec);
                var original = Bundle ? Inputs[i].GetMetadata("RelativePath") : Path.GetFileName(Inputs[i].ItemSpec);
                if (!identities.TryAdd(key, original) && !string.Equals(identities[key], original, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Duplicate white-label deployment identity '{key}'.");
            }
            return true;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or BadImageFormatException or UnauthorizedAccessException)
        {
            Log.LogErrorFromException(error);
            return false;
        }
    }

    private ITaskItem Prepare(ITaskItem input)
    {
        var source = input.ItemSpec;
        if (Bundle && source.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase))
        {
            var deps = Path.Combine(OutputDirectory, Path.GetFileName(source));
            var text = File.ReadAllText(source);
            // The runtime pack lists both shims. Keep only the file selected for publishing.
            const string apple = "runtimes/osx-arm64/native/libnetwiv-apple.dylib";
            if (text.Contains(apple, StringComparison.Ordinal))
            {
                var document = JsonNode.Parse(text)!.AsObject();
                foreach (var framework in document["targets"]!.AsObject())
                    foreach (var package in framework.Value!.AsObject())
                        if (package.Key.StartsWith("NetWiv.Desktop.MacOS/", StringComparison.Ordinal))
                            package.Value!["native"]?.AsObject().Remove(apple);
                text = document.ToJsonString();
            }
            foreach (var prefix in new[] { "NetWiv.Desktop", "NetWiv.Security.Vault", "netwiv.desktop", "netwiv.security.vault" })
                text = text.Replace(prefix, WhiteLabel.Identity(prefix), StringComparison.Ordinal);
            File.WriteAllText(deps, text);
            return new TaskItem(input) { ItemSpec = deps };
        }
        if (!source.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) return input;
        using var stream = File.OpenRead(source);
        using var pe = new PEReader(stream);
        if (!pe.HasMetadata) return input;
        var reader = pe.GetMetadataReader();
        var name = reader.GetString(reader.GetAssemblyDefinition().Name);
        var engine = WhiteLabel.IsEngine(name);
        if (!engine && !reader.AssemblyReferences.Any(handle => WhiteLabel.IsEngine(reader.GetString(reader.GetAssemblyReference(handle).Name))))
            return input;
        if (!reader.GetAssemblyDefinition().PublicKey.IsNil)
            throw new InvalidDataException($"Cannot specialize signed assembly '{Path.GetFileName(source)}' for white-label publishing.");
        if (engine && System.Diagnostics.FileVersionInfo.GetVersionInfo(source).ProductVersion is { } version &&
            version.Contains('+') && WhiteLabel.IsRevision(version.Split('+')[^1].Split('.')[^1]))
            throw new InvalidDataException($"Engine assembly '{name}' contains a source revision. Refresh the engine packages or rebuild with IncludeSourceRevisionInInformationalVersion=false.");

        stream.Position = 0;
        var image = new byte[checked((int)stream.Length)];
        stream.ReadExactly(image);
        var metadata = pe.PEHeaders.MetadataStartOffset;
        // #Strings contains namespaces, type names, module names and assembly references.
        // Never rewrite a whole PE or the whole blob heap (signatures and arbitrary binary data).
        var names = image.AsSpan(metadata + reader.GetHeapMetadataOffset(HeapIndex.String), reader.GetHeapSize(HeapIndex.String));
        ReplaceNames(names, engine);
        if (!engine)
        {
            // A module can declare or import types in the root namespace as well.
            foreach (var type in reader.TypeDefinitions)
                RenameRoot(reader.GetTypeDefinition(type).Namespace);
            foreach (var type in reader.TypeReferences)
                RenameRoot(reader.GetTypeReference(type).Namespace);
        }
        foreach (var handle in reader.CustomAttributes)
        {
            // Serialized type names and InternalsVisibleTo are stored in attribute values.
            var attribute = reader.GetCustomAttribute(handle);
            if (attribute.Value.IsNil) continue;
            var value = reader.GetBlobReader(attribute.Value);
            var offset = metadata + reader.GetHeapMetadataOffset(HeapIndex.Blob) + MetadataTokens.GetHeapOffset(attribute.Value);
            ReplaceNames(image.AsSpan(offset + PrefixLength(image[offset]), value.Length), engine);
        }
        if (engine)
        {
            foreach (var field in reader.FieldDefinitions)
            {
                var handle = reader.GetFieldDefinition(field).GetDefaultValue();
                if (handle.IsNil || reader.GetConstant(handle) is not { TypeCode: ConstantTypeCode.String } constant) continue;
                var offset = metadata + reader.GetHeapMetadataOffset(HeapIndex.Blob) + MetadataTokens.GetHeapOffset(constant.Value);
                var value = reader.GetBlobReader(constant.Value);
                WriteString(offset, value.ReadUTF16(value.Length));
            }
        }
        var heap = metadata + reader.GetHeapMetadataOffset(HeapIndex.UserString);
        for (var handle = reader.GetNextHandle(default(UserStringHandle)); !handle.IsNil; handle = reader.GetNextHandle(handle))
        {
            var value = reader.GetUserString(handle);
            if (engine || value is "NetWiv" or "NetWiv desktop" or "NetWiv Blazor" || value.TrimEnd() == "<h1>NetWiv Blazor</h1>"
                || value.Contains("__NETWIV_", StringComparison.Ordinal) || value.Contains("netwiv:desktop-ready", StringComparison.Ordinal)
                || value.Contains("netwiv.localhost", StringComparison.Ordinal) || value.Contains("netwiv://app", StringComparison.Ordinal))
                WriteString(heap + MetadataTokens.GetHeapOffset(handle), value);
        }
        if (name == "NetWiv.Desktop" && pe.PEHeaders.TryGetDirectoryOffset(pe.PEHeaders.CorHeader!.ResourcesDirectory, out var startOfResources))
        {
            foreach (var handle in reader.ManifestResources)
            {
                var resource = reader.GetManifestResource(handle);
                if (!resource.Implementation.IsNil || reader.GetString(resource.Name) != "ILLink.LinkAttributes.xml") continue;
                var blob = image.AsSpan(checked(startOfResources + (int)resource.Offset));
                ReplaceNames(blob.Slice(4, System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(blob)), true);
            }
        }
        if (Bundle)
        {
            // A managed single-file bundle retains PE debug records and Win32 version data.
            foreach (var debug in pe.ReadDebugDirectory())
                if (debug.Type == DebugDirectoryEntryType.CodeView && debug.DataSize > 24)
                    image.AsSpan(debug.DataPointer + 24, debug.DataSize - 24).Clear();
            if (engine)
            {
                var resources = pe.PEHeaders.PEHeader!.ResourceTableDirectory;
                if (pe.PEHeaders.TryGetDirectoryOffset(resources, out var start))
                {
                    var data = image.AsSpan(start, resources.Size);
                    Replace(data, "N\0e\0t\0W\0i\0v\0"u8, "A\0p\0p\0W\0e\0b\0"u8);
                }
                if (name == "NetWiv.Desktop.Blazor" && pe.PEHeaders.TryGetDirectoryOffset(pe.PEHeaders.CorHeader!.ResourcesDirectory, out var managed))
                    ReplaceNames(image.AsSpan(managed, pe.PEHeaders.CorHeader.ResourcesDirectory.Size), true);
            }
        }
        var target = Path.Combine(OutputDirectory, engine ? WhiteLabel.Identity(Path.GetFileName(source)) : Path.GetFileName(source));
        File.WriteAllBytes(target, image);
        var result = new TaskItem(input) { ItemSpec = target };
        if (Bundle && engine) result.SetMetadata("RelativePath", WhiteLabel.Identity(input.GetMetadata("RelativePath")));
        return result;

        void RenameRoot(StringHandle handle)
        {
            if (reader.StringComparer.Equals(handle, "NetWiv"))
                "AppWeb"u8.CopyTo(image.AsSpan(metadata + reader.GetHeapMetadataOffset(HeapIndex.String) + MetadataTokens.GetHeapOffset(handle)));
        }

        void WriteString(int offset, string value)
        {
            var replacement = WhiteLabel.Identity(value);
            if (replacement != value)
                Encoding.Unicode.GetBytes(replacement, image.AsSpan(offset + PrefixLength(image[offset]), value.Length * 2));
        }
    }

    private static int PrefixLength(byte first) => first < 128 ? 1 : first < 192 ? 2 : 4;

    private static void ReplaceNames(Span<byte> bytes, bool engine)
    {
        // Consumer namespaces and custom attributes can encode application contracts.
        if (!engine)
        {
            Replace(bytes, "NetWiv.Desktop"u8, "AppWeb.Desktop"u8);
            Replace(bytes, "NetWiv.Security.Vault"u8, "AppWeb.Security.Vault"u8);
            Replace(bytes, "AddNetWivDesktopBlazor"u8, "AddAppWebDesktopBlazor"u8);
            Replace(bytes, "__NetWivInit_"u8, "__AppWebInit_"u8);
            return;
        }
        Replace(bytes, "NetWiv"u8, "AppWeb"u8);
        Replace(bytes, "netwiv"u8, "appweb"u8);
        Replace(bytes, "NETWIV"u8, "APPWEB"u8);
    }

    private static void Replace(Span<byte> bytes, ReadOnlySpan<byte> from, ReadOnlySpan<byte> to)
    {
        int index;
        while ((index = bytes.IndexOf(from)) >= 0)
        {
            to.CopyTo(bytes[index..]);
            bytes = bytes[(index + from.Length)..];
        }
    }
}
