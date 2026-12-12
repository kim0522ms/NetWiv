using Microsoft.Build.Framework;
using NetWiv.Toolchain;

namespace NetWiv.Desktop.Sdk;

public sealed class StageDesktopResources : Microsoft.Build.Utilities.Task
{
    [Required] public string ConfigurationPath { get; set; } = "";
    [Required] public string ApplicationDirectory { get; set; } = "";
    [Required] public string DestinationDirectory { get; set; } = "";

    public override bool Execute()
    {
        try
        {
            var config = DesktopConfiguration.Load(ApplicationDirectory, ConfigurationPath);
            DeploymentResources.Stage(config.ApplicationDirectory, config.Deployment.Resources, DestinationDirectory, config.Deployment.WhiteLabel);
            return true;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or System.Text.Json.JsonException)
        {
            Log.LogError("NetWiv resource staging failed: {0}", exception.Message);
            return false;
        }
    }
}
