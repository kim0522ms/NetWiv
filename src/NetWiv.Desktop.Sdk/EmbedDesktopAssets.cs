using Microsoft.Build.Framework;
using NetWiv.Desktop.Assets;
using NetWiv.Toolchain;

namespace NetWiv.Desktop.Sdk;

public sealed class EmbedDesktopAssets : Microsoft.Build.Utilities.Task
{
    [Required] public string SourceDirectory { get; set; } = "";
    [Required] public string OutputFile { get; set; } = "";
    public bool WhiteLabel { get; set; }
    public bool Opaque { get; set; }
    public string ContractDirectory { get; set; } = "";
    public string? ScopedCssBundle { get; set; }
    public string? ScopedCssName { get; set; }

    public override bool Execute()
    {
        try
        {
            var stage = Path.Combine(Path.GetDirectoryName(OutputFile)!, "wwwroot");
            var audit = new IpcAudit(Opaque ? Path.Combine(ContractDirectory, "ipc.contract.json") : null);
            if (Opaque)
            {
                if (!audit.Opaque) throw new InvalidDataException("Run the Release frontend prebuild first.");
                IpcAudit.VerifyAssets(SourceDirectory, audit.Fingerprint!);
            }
            AssetPipeline.Stage(SourceDirectory, stage, WhiteLabel, ScopedCssBundle, ScopedCssName, Opaque);
            audit.DirectoryTree(stage);
            if (audit.Failed) throw new InvalidDataException("Protected asset audit failed before encryption.");
            var files = AssetPipeline.Inspect(stage).Assets.Select(entry =>
            {
                var key = entry.Key;
                if (WhiteLabel && (key == "_desktop-bridge.js" || key.StartsWith("_desktop-bridge/", StringComparison.Ordinal)))
                    key = "netwiv-desktop" + key["_desktop-bridge".Length..];
                return new AssetFile(key, File.ReadAllBytes(Path.Combine(stage, entry.Key)));
            });
            using var output = File.Create(OutputFile);
            AssetBundle.WriteApplication(output, files);
            return true;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or
            KeyNotFoundException or InvalidOperationException or System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException)
        { Log.LogError("Cannot embed application assets: {0}", e.Message); return false; }
    }
}
