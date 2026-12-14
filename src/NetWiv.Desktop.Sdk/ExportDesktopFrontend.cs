using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Build.Framework;

namespace NetWiv.Desktop.Sdk;

public sealed class ExportDesktopFrontend : Microsoft.Build.Utilities.Task
{
    [Required] public string GeneratedDirectory { get; set; } = "";
    [Required] public string OutputDirectory { get; set; } = "";

    public override bool Execute()
    {
        try
        {
            const string prefix = "// netwiv-desktop-contract-v1:";
            var inputs = Directory.Exists(GeneratedDirectory) ? Directory.EnumerateFiles(GeneratedDirectory, "NetWivDesktopFrontendContract.g.cs", SearchOption.AllDirectories).ToArray() : [];
            if (inputs.Length == 0) return true;
            if (inputs.Length != 1) throw new InvalidDataException("Exactly one generated desktop frontend contract is allowed per application.");
            var markers = File.ReadLines(inputs[0]).Where(line => line.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
            if (markers.Length != 1 || markers[0].Length > 16 * 1024 * 1024) throw new InvalidDataException("The generated desktop contract marker is invalid.");
            var bytes = Convert.FromBase64String(markers[0][prefix.Length..]);
            var contract = JsonSerializer.Deserialize(bytes, DesktopContractJsonContext.Default.GeneratedDesktopContract)
                ?? throw new InvalidDataException("The generated desktop contract is missing.");
            if (contract.Typescript is null || contract.Schema is null) throw new InvalidDataException("The generated desktop contract payload is incomplete.");
            Directory.CreateDirectory(OutputDirectory);
            Write("endpoints.ts", contract.Typescript); Write("endpoints.schema.json", contract.Schema);
            if (contract.Identities is not null) Write("ipc.contract.json", contract.Identities);
            return true;
            void Write(string name, string contents)
            {
                var path = Path.Combine(OutputDirectory, name);
                if (!File.Exists(path) || File.ReadAllText(path) != contents) File.WriteAllText(path, contents, new UTF8Encoding(false));
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or ArgumentException or FormatException or UnauthorizedAccessException or JsonException)
        { Log.LogError("Cannot export the generated desktop contract: {0}", exception.Message); return false; }
    }
}

internal sealed class GeneratedDesktopContract
{
    public string? Typescript { get; set; }
    public string? Identities { get; set; }
    public string? Schema { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(GeneratedDesktopContract))]
internal partial class DesktopContractJsonContext : JsonSerializerContext;
