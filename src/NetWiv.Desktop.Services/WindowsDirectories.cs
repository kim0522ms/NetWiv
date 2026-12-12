using System.Runtime.InteropServices;

namespace NetWiv.Desktop.Services;

public sealed unsafe partial class WindowsDesktopServices
{
    public AppDirectories GetDirectories(string applicationId) => WindowsDirectories.Get(applicationId);
    public string GetDirectory(DesktopFolder folder, string? applicationId = null) => WindowsDirectories.Resolve(folder, applicationId);
}

internal static partial class WindowsDirectories
{
    internal static string Resolve(DesktopFolder folder, string? applicationId)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (folder is DesktopFolder.Config or DesktopFolder.Data or DesktopFolder.Cache or DesktopFolder.Runtime or DesktopFolder.Resources or DesktopFolder.AppLog)
        {
            var directories = Get(applicationId ?? throw new ArgumentNullException(nameof(applicationId)));
            return folder switch { DesktopFolder.Config => directories.Config, DesktopFolder.Data => directories.Data,
                DesktopFolder.Cache => directories.Cache, DesktopFolder.Runtime => directories.Runtime,
                DesktopFolder.AppLog => Path.Combine(Path.GetDirectoryName(directories.Data)!, "Logs"), _ => directories.Resources };
        }
        if (folder == DesktopFolder.Temp) return Path.GetTempPath();
        if (folder is DesktopFolder.Executable or DesktopFolder.Font)
            throw new PlatformNotSupportedException("Windows does not define a corresponding user executable or font directory in this desktop contract.");
        var id = folder switch
        {
            DesktopFolder.Home => "5E6C858F-0E22-4760-9AFE-EA3317B67173",
            DesktopFolder.Desktop => "B4BFCC3A-DB2C-424C-B029-7FE99A87C641",
            DesktopFolder.Documents => "FDD39AD0-238F-46AF-ADB4-6C85480369C7",
            DesktopFolder.Downloads => "374DE290-123F-4565-9164-39C4925E467B",
            DesktopFolder.Music => "4BD8D571-6D19-48D3-BE97-422220080E43",
            DesktopFolder.Pictures => "33E28130-4E1E-4676-835A-98395C3BC3BB",
            DesktopFolder.Videos => "18989B1D-99B5-455B-841C-AB7C74E4DDFC",
            DesktopFolder.LocalData => "F1B32785-6FBA-4FCF-9D55-7B8E7F157091",
            DesktopFolder.RoamingData => "3EB685DB-65F9-4CF6-A03A-E3EF65729F3D",
            DesktopFolder.Public => "DFDF76A2-C82A-4D63-906A-5644AC457385",
            DesktopFolder.Templates => "A63293E8-664E-48DB-A079-DF759E0509F7",
            _ => throw new ArgumentOutOfRangeException(nameof(folder))
        };
        return Known(new Guid(id));
    }
    internal static AppDirectories Get(string applicationId)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationId);
        if (applicationId is "." or ".." || applicationId.EndsWith('.')
            || applicationId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_')))
            throw new ArgumentException("Application identity must contain only ASCII letters, digits, dots, underscores and hyphens.", nameof(applicationId));
        var stem = applicationId.Split('.')[0].ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) && stem[3] is >= '1' and <= '9'))
            throw new ArgumentException("Application identity is a reserved Windows path name.", nameof(applicationId));
        var local = Path.Combine(Known(new Guid("F1B32785-6FBA-4FCF-9D55-7B8E7F157091")), applicationId);
        var roaming = Path.Combine(Known(new Guid("3EB685DB-65F9-4CF6-A03A-E3EF65729F3D")), applicationId);
        return new AppDirectories(roaming, Path.Combine(local, "Data"), Path.Combine(local, "Cache"), Path.Combine(local, "Runtime"), Path.Combine(AppContext.BaseDirectory, "resources"));
    }
    private static string Known(Guid id)
    {
        Marshal.ThrowExceptionForHR(SHGetKnownFolderPath(in id, 0, 0, out var path));
        try { return Marshal.PtrToStringUni(path) ?? throw new InvalidDataException("Known folder path is empty."); }
        finally { Marshal.FreeCoTaskMem(path); }
    }
    [LibraryImport("shell32")] private static partial int SHGetKnownFolderPath(in Guid id, uint flags, nint token, out nint path);
}
