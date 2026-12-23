using System.Xml.Linq;
using Microsoft.Build.Framework;
using NetWiv.Toolchain;

namespace NetWiv.Desktop.Sdk;

public sealed class WriteDesktopDeploymentManifest : Microsoft.Build.Utilities.Task
{
    [Required] public string PublishDirectory { get; set; } = "";
    public string RuntimeIdentifier { get; set; } = "";
    public string HostRuntimeIdentifier { get; set; } = "";
    public ITaskItem[] RuntimeReferences { get; set; } = [];
    public string Fingerprint { get; set; } = "";
    public bool ProtectedAssets { get; set; }
    public string ContractDirectory { get; set; } = "";
    public bool WhiteLabel { get; set; }
    public string Executable { get; set; } = "";

    public override bool Execute()
    {
        try
        {
            var rid = string.IsNullOrEmpty(RuntimeIdentifier) ? HostRuntimeIdentifier : RuntimeIdentifier;
            var expected = rid switch { "win-x64" => ("Windows", "windows"), "linux-x64" or "linux-arm64" => ("Linux", "linux"), "osx-arm64" => ("MacOS", "macos"), _ => throw new InvalidDataException("Deployment publishing requires win-x64, linux-x64, linux-arm64 or osx-arm64.") };
            var backends = new[] { "NetWiv.Desktop.Windows", "NetWiv.Desktop.Linux", "NetWiv.Desktop.MacOS" };
            var references = RuntimeReferences.Select(reference => Path.GetFileNameWithoutExtension(reference.ItemSpec)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var backend = references.Contains("NetWiv.Desktop." + expected.Item1) ? expected.Item2 : "none";
            if (backend == "none" && backends.Any(references.Contains))
                throw new InvalidDataException("The referenced NetWiv desktop backend does not match the published RID.");
            if (WhiteLabel)
            {
                DeploymentPayload.CheckNames(PublishDirectory);
                if (Executable.Length == 0) throw new InvalidDataException("Missing white-label executable name.");
                Toolchain.WhiteLabel.VerifyExecutable(Path.Combine(PublishDirectory, Executable), EngineRevisions());
            }
            if (ProtectedAssets && (Directory.Exists(Path.Combine(PublishDirectory, "wwwroot")) ||
                File.Exists(Path.Combine(PublishDirectory, WhiteLabel ? "app.assets.json" : "netwiv.assets.json"))))
                throw new InvalidDataException("Protected assets require an output without previous loose web files.");
            DeploymentPayload.Write(PublishDirectory, rid, backend, WhiteLabel, Fingerprint.Length == 0 ? null : Fingerprint, ProtectedAssets);
            if (Fingerprint.Length != 0 || ProtectedAssets)
            {
                var audit = new IpcAudit(Fingerprint.Length == 0 ? null : Path.Combine(ContractDirectory, "ipc.contract.json"), seedFile: Fingerprint.Length == 0 ? null : Environment.GetEnvironmentVariable("NETWIV_IPC_SEED_FILE"));
                audit.DirectoryTree(PublishDirectory);
                if (audit.Failed || ProtectedAssets && audit.Bundles != 1)
                {
                    audit.Report();
                    throw new InvalidDataException("Published artifact audit failed. Use audit --details outside the distribution.");
                }
            }
            return true;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or System.Text.Json.JsonException or System.Xml.XmlException)
        {
            Log.LogError("NetWiv deployment metadata failed: {0}", exception.Message);
            return false;
        }
    }

    private IEnumerable<string> EngineRevisions()
    {
        foreach (var reference in RuntimeReferences)
        {
            var id = reference.GetMetadata("NuGetPackageId");
            if (!Toolchain.WhiteLabel.IsEngine(Path.GetFileNameWithoutExtension(reference.ItemSpec)) || id.Length == 0) continue;
            var relative = reference.GetMetadata("PathInPackage").Replace('/', Path.DirectorySeparatorChar);
            var path = reference.GetMetadata("FullPath");
            if (relative.Length == 0 || !path.EndsWith(relative, StringComparison.OrdinalIgnoreCase)) continue;
            var manifest = Path.Combine(path[..^relative.Length], id.ToLowerInvariant() + ".nuspec");
            if (!File.Exists(manifest)) continue;
            var repository = XElement.Load(manifest).Descendants().FirstOrDefault(element => element.Name.LocalName == "repository");
            if ((string?)repository?.Attribute("commit") is { } revision) yield return revision;
        }
    }
}
