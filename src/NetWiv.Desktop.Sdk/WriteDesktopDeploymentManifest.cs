using Microsoft.Build.Framework;
using NetWiv.Toolchain;

namespace NetWiv.Desktop.Sdk;

public sealed class WriteDesktopDeploymentManifest : Microsoft.Build.Utilities.Task
{
    [Required] public string PublishDirectory { get; set; } = "";
    public string RuntimeIdentifier { get; set; } = "";
    public string HostRuntimeIdentifier { get; set; } = "";
    public ITaskItem[] RuntimeReferences { get; set; } = [];
    public bool WhiteLabel { get; set; }
    public string Executable { get; set; } = "";

    public override bool Execute()
    {
        try
        {
            var rid = string.IsNullOrEmpty(RuntimeIdentifier) ? HostRuntimeIdentifier : RuntimeIdentifier;
            var expected = rid switch { "win-x64" => ("Windows", "windows"), "linux-x64" => ("Linux", "linux"), "osx-arm64" => ("MacOS", "macos"), _ => throw new InvalidDataException("Deployment publishing requires win-x64, linux-x64 or osx-arm64.") };
            var backends = new[] { "NetWiv.Desktop.Windows", "NetWiv.Desktop.Linux", "NetWiv.Desktop.MacOS" };
            var references = RuntimeReferences.Select(reference => Path.GetFileNameWithoutExtension(reference.ItemSpec)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var backend = references.Contains("NetWiv.Desktop." + expected.Item1) ? expected.Item2 : "none";
            if (backend == "none" && backends.Any(references.Contains))
                throw new InvalidDataException("The referenced NetWiv desktop backend does not match the published RID.");
            if (WhiteLabel)
            {
                DeploymentPayload.CheckNames(PublishDirectory);
                if (Executable.Length == 0) throw new InvalidDataException("Missing white-label executable name.");
                Toolchain.WhiteLabel.VerifyExecutable(Path.Combine(PublishDirectory, Executable));
            }
            DeploymentPayload.Write(PublishDirectory, rid, backend, WhiteLabel);
            return true;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or System.Text.Json.JsonException)
        {
            Log.LogError("NetWiv deployment metadata failed: {0}", exception.Message);
            return false;
        }
    }
}
