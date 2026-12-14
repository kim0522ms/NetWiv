using Microsoft.Build.Framework;
using NetWiv.Toolchain;

namespace NetWiv.Desktop.Sdk;

public sealed class VerifyIpcContract : Microsoft.Build.Utilities.Task
{
    [Required] public string ContractDirectory { get; set; } = "";
    [Required] public string AssetsDirectory { get; set; } = "";
    public bool Opaque { get; set; }
    [Output] public string Fingerprint { get; set; } = "";

    public override bool Execute()
    {
        try
        {
            if (!Opaque)
            {
                if (File.Exists(Path.Combine(AssetsDirectory, "ipc.fingerprint")))
                    throw new InvalidDataException("Opaque frontend with a named host. Rebuild the frontend.");
                return true;
            }
            var audit = new IpcAudit(Path.Combine(ContractDirectory, "ipc.contract.json"), seedFile: Environment.GetEnvironmentVariable("NETWIV_IPC_SEED_FILE"));
            if (!audit.Opaque) throw new InvalidDataException("Rebuild the opaque host.");
            Fingerprint = IpcAudit.VerifyAssets(AssetsDirectory, audit.Fingerprint!);
            audit.DirectoryTree(AssetsDirectory);
            if (audit.Failed) throw new InvalidDataException("IPC frontend audit failed. Run audit --details on the frontend build.");
            return true;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or
            KeyNotFoundException or InvalidOperationException or System.Text.Json.JsonException)
        { Log.LogError("Cannot verify IPC assets: {0}", e.Message); return false; }
    }
}
