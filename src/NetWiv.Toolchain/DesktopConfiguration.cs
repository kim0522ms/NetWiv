using System.Text.Json;
using System.Text.Json.Serialization;

namespace NetWiv.Toolchain;

public sealed class DesktopConfiguration
{
    public int SchemaVersion { get; set; }
    public string Project { get; set; } = "App.csproj";
    public string AssetsDirectory { get; set; } = "wwwroot";
    public string? FrontendContractDirectory { get; set; }
    public ToolCommand? BeforeBuild { get; set; }
    public DevelopmentServer? DevServer { get; set; }
    public ApplicationIdentity Application { get; set; } = new();
    public DeploymentConfiguration Deployment { get; set; } = new();
    internal string ConfigurationText { get; private set; } = "";
    [JsonIgnore] public string ConfigurationPath { get; private set; } = "";
    [JsonIgnore] public string ApplicationDirectory { get; private set; } = "";

    public static DesktopConfiguration Load(string directory, string? configurationPath = null)
    {
        directory = Path.GetFullPath(directory);
        var path = ResolveChild(directory, configurationPath is null ? "netwiv.conf.json" :
            Path.IsPathRooted(configurationPath) ? Path.GetRelativePath(directory, configurationPath) : configurationPath);
        var text = File.ReadAllText(path);
        using var document = JsonDocument.Parse(text);
        RejectDuplicateProperties(document.RootElement);
        var result = JsonSerializer.Deserialize(document.RootElement, ConfigurationJsonContext.Default.DesktopConfiguration)
            ?? throw new InvalidDataException("The desktop configuration must be an object.");
        result.ConfigurationText = text;
        result.ConfigurationPath = path;
        result.ApplicationDirectory = directory;
        if (result.SchemaVersion != 1)
            throw new InvalidDataException("netwiv.conf.json requires schemaVersion 1.");
        var project = ResolveChild(directory, result.Project);
        if (!project.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || !File.Exists(project))
            throw new InvalidDataException("project must name an existing .csproj within the application directory.");
        ResolveChild(directory, result.AssetsDirectory);
        if (result.FrontendContractDirectory is not null) ResolveChild(directory, result.FrontendContractDirectory);
        (result.Application ?? throw new InvalidDataException("application must be an object.")).Validate(directory);
        (result.Deployment ?? throw new InvalidDataException("deployment must be an object.")).Validate(directory);
        if (result.Deployment.WhiteLabel)
        {
            if (result.Application.Name is "NetWiv" or "NetWiv desktop") result.Application.Name = result.Application.ExecutableName;
            foreach (var value in new[] { result.Application.ExecutableName, result.Application.Name, result.Application.Identifier,
                                          result.Application.Publisher, result.Application.Description,
                                          result.Deployment.Windows.ShortcutName }.Concat(result.Deployment.Resources))
                if (value?.Contains("netwiv", StringComparison.OrdinalIgnoreCase) == true)
                    throw new InvalidDataException($"deployment.whiteLabel requires a neutral application, shortcut or resource name. Rename '{value}'.");
        }
        result.Application.Integration.ValidateWindows(result.Deployment.Windows, result.Application.Identifier);
        result.BeforeBuild?.Validate();
        if (result.DevServer is not null) (result.DevServer.Command ?? throw new InvalidDataException("devServer.command is required.")).Validate();
        if (result.DevServer is not null && (!Uri.TryCreate(result.DevServer.ReadyUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != "http" && uri.Scheme != "https") || !uri.IsLoopback))
            throw new InvalidDataException("devServer.readyUrl must be an absolute loopback HTTP(S) URL.");
        return result;
    }

    private static void RejectDuplicateProperties(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new InvalidDataException("Configuration properties must be unique within each object.");
                RejectDuplicateProperties(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) RejectDuplicateProperties(item);
    }

    public static string ResolveChild(string directory, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.Contains(':'))
            throw new InvalidDataException("Application paths must be relative to the application directory.");
        var root = Path.GetFullPath(directory);
        var full = Path.GetFullPath(Path.Combine(root, relative));
        var child = Path.GetRelativePath(root, full);
        if (child == "." || child == ".." || child.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidDataException("Application paths must stay within the application directory.");
        var current = root;
        foreach (var segment in child.Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, segment);
            if ((File.Exists(current) || Directory.Exists(current)) &&
                (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Application paths cannot traverse symbolic links or reparse points.");
        }
        return full;
    }
}

public sealed class ToolCommand
{
    public string FileName { get; set; } = "";
    public string[] Arguments { get; set; } = [];

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(FileName) || FileName.Contains('\0') || Arguments is null || Arguments.Any(arg => arg is null || arg.Contains('\0')))
            throw new InvalidDataException("A command requires fileName and valid arguments.");
    }
}

public sealed class DevelopmentServer
{
    public ToolCommand Command { get; set; } = new();
    public string ReadyUrl { get; set; } = "";
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, WriteIndented = true)]
[JsonSerializable(typeof(DesktopConfiguration))]
[JsonSerializable(typeof(AssetManifest))]
internal partial class ConfigurationJsonContext : JsonSerializerContext;
