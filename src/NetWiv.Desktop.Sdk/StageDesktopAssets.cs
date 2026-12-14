using Microsoft.Build.Framework;
using NetWiv.Toolchain;

namespace NetWiv.Desktop.Sdk;

public sealed class StageDesktopAssets : Microsoft.Build.Utilities.Task
{
    [Required] public string SourceDirectory { get; set; } = "";
    [Required] public string DestinationDirectory { get; set; } = "";
    public bool Opaque { get; set; }
    public bool WhiteLabel { get; set; }
    public string? ScopedCssBundle { get; set; }
    public string? ScopedCssName { get; set; }

    public override bool Execute()
    {
        try { AssetPipeline.Stage(SourceDirectory, DestinationDirectory, WhiteLabel, ScopedCssBundle, ScopedCssName, Opaque); return true; }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or System.Text.Json.JsonException)
        {
            Log.LogError("NetWiv asset staging failed: {0}", exception.Message);
            return false;
        }
    }
}
