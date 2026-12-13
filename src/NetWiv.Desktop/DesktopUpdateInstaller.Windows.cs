using System.Diagnostics;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace NetWiv.Desktop;

internal sealed partial class DesktopUpdateInstaller
{
    [SupportedOSPlatform("windows")]
    internal void ScheduleWindows(string path, string executable, bool restart)
    {
        using var worker = Process.Start(CreateWindowsWorker(path, executable, restart))
            ?? throw new IOException("The update worker did not start.");
    }

    [SupportedOSPlatform("windows")]
    internal ProcessStartInfo CreateWindowsWorker(string path, string executable, bool restart)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            CreateNoWindow = true,
            WorkingDirectory = Environment.SystemDirectory
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-Command", WindowsWorker })
            start.ArgumentList.Add(argument);
        start.Environment["UPDATE_PARENT"] = Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        start.Environment["UPDATE_EXECUTABLE"] = executable;
        start.Environment["UPDATE_PACKAGE"] = path;
        start.Environment["UPDATE_SHA"] = release.Sha256;
        start.Environment["UPDATE_VERSION"] = release.Version.ToString();
        start.Environment["UPDATE_RESULT"] = resultPath;
        start.Environment["UPDATE_RESTART"] = restart ? "1" : "0";
        start.Environment.Remove("UPDATE_RECOVERY");
        start.Environment.Remove("UPDATE_BACKUP_SHA");
        if (release.Extension == ".exe" && RecoveryHash(executable) is { } hash)
        {
            start.Environment["UPDATE_RECOVERY"] = Path.Combine(Path.GetDirectoryName(executable)!, ".app-recovery.exe");
            start.Environment["UPDATE_BACKUP_SHA"] = hash;
        }
        return start;
    }

    [SupportedOSPlatform("windows")]
    private string? RecoveryHash(string executable)
    {
        if (release.ApplicationId.Contains('\\')) return null;
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        {
            using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var key = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + release.ApplicationId + ".desktop");
            if (key?.GetValue("InstallLocation") is string directory &&
                Path.TrimEndingDirectorySeparator(directory).Equals(Path.GetDirectoryName(executable), StringComparison.OrdinalIgnoreCase) &&
                key.GetValue("DisplayVersion") is string version && Version.TryParse(version, out var installed) && installed == current &&
                key.GetValue("RecoverySha256") is string hash && hash.Length == 64 && hash.All(Uri.IsHexDigit))
                return hash;
        }
        return null;
    }

    // A fixed command, with no user input interpolated into its source or inherited execution-policy changes.
    // Hold each validated file open without write/delete sharing through installation.
    private const string WindowsWorker = """
        $ErrorActionPreference = 'Stop'
        $result = $env:UPDATE_RESULT
        $package = $env:UPDATE_PACKAGE
        $app = $env:UPDATE_EXECUTABLE
        $backup = $package + '.' + [Guid]::NewGuid().ToString('N') + '.exe'
        $state = 'Failed'
        $code = $null
        $started = $false
        $restore = $null
        function Open-VerifiedPackage($path, $expected) {
            $file = [IO.File]::OpenRead($path)
            try {
                $sha256 = [Security.Cryptography.SHA256]::Create()
                try { $digest = [BitConverter]::ToString($sha256.ComputeHash($file)).Replace('-', '') }
                finally { $sha256.Dispose() }
                if ($digest -ne $expected) { throw 'Installer checksum mismatch.' }
                return $file
            } catch { $file.Dispose(); throw }
        }
        function Set-InstallationResult {
            $tmp = $result + '.' + [Guid]::NewGuid().ToString('N')
            [IO.File]::WriteAllText($tmp, ($env:UPDATE_VERSION + '|' + $state + '|' + $code))
            [IO.File]::Replace($tmp, $result, $tmp + '.old')
            [IO.File]::Delete($tmp + '.old')
        }
        try {
            $parent = Get-Process -Id ([int]$env:UPDATE_PARENT) -ErrorAction SilentlyContinue
            if ($parent -and !$parent.WaitForExit(120000)) { $env:UPDATE_RESTART = '0'; throw 'Application did not exit.' }
            $file = Open-VerifiedPackage $package $env:UPDATE_SHA
            if ($env:UPDATE_RECOVERY) {
                [IO.File]::Copy($env:UPDATE_RECOVERY, $backup)
                $restore = Open-VerifiedPackage $backup $env:UPDATE_BACKUP_SHA
            }
            $started = $true
            if ([IO.Path]::GetExtension($package) -eq '.msi') {
                $msi = [IO.Path]::Combine([Environment]::SystemDirectory, 'msiexec.exe')
                $process = Start-Process -FilePath $msi -ArgumentList ('/i "' + $package + '" /norestart') -Wait -PassThru
            } else {
                $process = Start-Process -FilePath $package -Wait -PassThru
            }
            $code = $process.ExitCode
            if ($code -in 1641,3010) { $state = 'RestartRequired' }
            elseif ($code -in 1602,1223) { $state = 'Cancelled' }
            elseif ($code -eq 0 -and [IO.File]::Exists($app)) { $state = 'Installed' }
        } catch {
            if ($_.Exception.NativeErrorCode -eq 1223) { $state = 'Cancelled'; $code = 1223 }
        } finally {
            if ($file) { $file.Dispose() }
            try {
                if ($restore -and $started -and $state -eq 'Failed') {
                    $repair = Start-Process -FilePath $backup -ArgumentList ('/S /D=' + [IO.Path]::GetDirectoryName($app)) -Wait -PassThru
                    if ($repair.ExitCode -eq 0 -and [IO.File]::Exists($app)) { $state = 'Recovered' }
                }
            } finally {
                if ($restore) { $restore.Dispose() }
                [IO.File]::Delete($backup)
                Set-InstallationResult
                if ($env:UPDATE_RESTART -eq '1' -and $state -ne 'RestartRequired' -and [IO.File]::Exists($app)) {
                    try { Start-Process -FilePath $app -WorkingDirectory ([IO.Path]::GetDirectoryName($app)) }
                    catch { $state = 'Failed'; Set-InstallationResult }
                }
            }
        }
        """;
}
