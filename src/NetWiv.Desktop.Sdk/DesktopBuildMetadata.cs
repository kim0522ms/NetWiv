using System.Xml.Linq;
using Microsoft.Build.Framework;
using NetWiv.Toolchain;

namespace NetWiv.Desktop.Sdk;

public sealed class DesktopBuildMetadata : Microsoft.Build.Utilities.Task
{
    [Required] public string ConfigurationPath { get; set; } = "";
    [Required] public string IntermediateDirectory { get; set; } = "";
    public string ApplicationDirectory { get; set; } = "";
    public string RuntimeIdentifier { get; set; } = "";
    [Output] public string Product { get; set; } = "";
    [Output] public string Version { get; set; } = "";
    [Output] public string FileVersion { get; set; } = "";
    [Output] public string Company { get; set; } = "";
    [Output] public string Description { get; set; } = "";
    [Output] public string Manifest { get; set; } = "";
    [Output] public string Icon { get; set; } = "";
    [Output] public string FrontendOutput { get; set; } = "";
    [Output] public string AssetsDirectory { get; set; } = "";
    [Output] public bool ProtectAssets { get; set; }
    [Output] public bool OpaqueIpc { get; set; }
    [Output] public bool OpaqueArguments { get; set; }
    [Output] public bool AllIpcFields { get; set; }
    [Output] public bool WhiteLabel { get; set; }

    public override bool Execute()
    {
        try
        {
            var root = string.IsNullOrEmpty(ApplicationDirectory) ? Path.GetDirectoryName(Path.GetFullPath(ConfigurationPath))! : Path.GetFullPath(ApplicationDirectory);
            var config = DesktopConfiguration.Load(root, ConfigurationPath);
            ProtectAssets = config.Deployment.ProtectAssets;
            OpaqueIpc = config.Deployment.Ipc?.IdentifierMode == "opaque";
            OpaqueArguments = config.Deployment.Ipc?.ArgumentMode == "opaque";
            AllIpcFields = config.Deployment.Ipc?.FieldMode == "all";
            WhiteLabel = config.Deployment.WhiteLabel;
            AssetsDirectory = DesktopConfiguration.ResolveChild(root, config.AssetsDirectory);
            Product = config.Application.Name; Version = config.Application.Version;
            FileVersion = Version + ".0"; Company = config.Application.Publisher; Description = config.Application.Description;
            if (config.FrontendContractDirectory is not null) FrontendOutput = DesktopConfiguration.ResolveChild(root, config.FrontendContractDirectory);
            if (RuntimeIdentifier != "win-x64") return true;
            var directory = Path.GetFullPath(IntermediateDirectory); Directory.CreateDirectory(directory);
            Manifest = Path.Combine(directory, "netwiv.application.manifest");
            XNamespace assembly = "urn:schemas-microsoft-com:asm.v1";
            XNamespace trust = "urn:schemas-microsoft-com:asm.v3";
            XNamespace compatibility = "urn:schemas-microsoft-com:compatibility.v1";
            XNamespace settings = "http://schemas.microsoft.com/SMI/2016/WindowsSettings";
            var document = new XDocument(new XDeclaration("1.0", "utf-8", null), new XElement(assembly + "assembly", new XAttribute("manifestVersion", "1.0"),
                new XElement(assembly + "assemblyIdentity", new XAttribute("type", "win32"), new XAttribute("name", config.Application.Identifier), new XAttribute("version", FileVersion)),
                new XElement(trust + "trustInfo", new XElement(trust + "security", new XElement(trust + "requestedPrivileges",
                    new XElement(trust + "requestedExecutionLevel", new XAttribute("level", "asInvoker"), new XAttribute("uiAccess", "false"))))),
                new XElement(compatibility + "compatibility", new XElement(compatibility + "application", new XElement(compatibility + "supportedOS", new XAttribute("Id", "{8e0f7a12-bfb3-4fe8-b9a5-48fd50a15a9a}")))),
                new XElement(trust + "application", new XElement(trust + "windowsSettings", new XElement(settings + "dpiAwareness", "PerMonitorV2"), new XElement(settings + "longPathAware", "true")))));
            var text = document.ToString();
            if (!File.Exists(Manifest) || File.ReadAllText(Manifest) != text) File.WriteAllText(Manifest, text);
            if (config.Application.WindowsIcon is not null) Icon = DesktopConfiguration.ResolveChild(root, config.Application.WindowsIcon);
            return true;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException or System.Text.Json.JsonException)
        { Log.LogError("Invalid desktop application metadata: {0}", exception.Message); return false; }
    }
}
