using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace NetWiv.Desktop;

public enum UpdateInstallationState
{
    Installing, Installed, Started, RestartRequired, ManualInstallRequired, Cancelled, Failed, Recovered
}

/// <summary>Installed describes installer completion. Started confirms the target version completed application startup.</summary>
public sealed record UpdateInstallation(Version Version, UpdateInstallationState State, int? ExitCode = null);

internal sealed partial class DesktopUpdateInstaller(
    string resultPath, Version current, UpdateRelease release, string publicKey, byte[] signedFeed)
{
    internal static UpdateInstallation? Read(string path)
    {
        // This is a status receipt only. Never take an executable path or installation authority from it.
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (file.Length > 256) return null;
            using var reader = new StreamReader(file);
            var fields = reader.ReadToEnd().Split('|');
            if (fields.Length != 3 || !Version.TryParse(fields[0], out var version) ||
                !Enum.TryParse<UpdateInstallationState>(fields[1], out var state) || !Enum.IsDefined(state)) return null;
            if (fields[2].Length == 0) return new(version, state);
            return int.TryParse(fields[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var code) ? new(version, state, code) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static void Write(string path, UpdateInstallation result)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temporary, FormattableString.Invariant($"{result.Version}|{result.State}|{result.ExitCode}"));
            File.Move(temporary, path, true);
        }
        finally { File.Delete(temporary); }
    }

    private void Report(UpdateInstallationState state, int? code = null) => Write(resultPath, new(release.Version, state, code));

    internal void Install(string path, bool restart)
    {
        if (UpdateRelease.Verify(signedFeed, publicKey, release.ApplicationId) != release)
            throw new InvalidDataException("The signed installer no longer matches this update.");
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("A packaged application is required.");
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Updates require an application executable.");
        Report(UpdateInstallationState.Installing);
        try
        {
            if (OperatingSystem.IsWindows()) ScheduleWindows(path, executable, restart);
            else if (OperatingSystem.IsMacOS()) InstallMac(path, executable, restart);
            else if (OperatingSystem.IsLinux() && release.Extension == ".appimage") InstallImage(path, executable, restart);
            else
            {
                var package = PackageIdentity(path, executable);
                InstallLinuxPackage(path, executable, restart, Run, version => InstalledVersion(executable, package, version));
            }
        }
        catch
        {
            Report(UpdateInstallationState.Failed);
            throw;
        }
    }

    private static int Run(string file, params string[] arguments)
    {
        var start = new ProcessStartInfo(file);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("Installation tool did not start.");
        process.WaitForExit();
        return process.ExitCode;
    }

    private static void Start(string executable)
    {
        using var process = Process.Start(new ProcessStartInfo(executable)
        {
            WorkingDirectory = Path.GetDirectoryName(executable)!
        }) ?? throw new IOException("Updated application did not start.");
    }

    private static bool Matches(string path, UpdateRelease expected)
    {
        using var input = File.OpenRead(path);
        return input.Length == expected.Size && Convert.ToHexString(SHA256.HashData(input)).Equals(expected.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    private static string QueryPackage(string tool, params string[] arguments)
    {
        var start = new ProcessStartInfo(tool) { RedirectStandardOutput = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var query = Process.Start(start) ?? throw new IOException("Package query failed.");
        var value = query.StandardOutput.ReadToEnd().TrimEnd();
        query.WaitForExit();
        return query.ExitCode == 0 ? value : "";
    }

    private string PackageIdentity(string path, string executable)
    {
        var deb = release.Extension == ".deb";
        var package = deb
            ? QueryPackage("/usr/bin/dpkg-deb", "--field", path, "Package")
            : QueryPackage("/usr/bin/rpm", "-qp", "--qf", "%{NAME}", path);
        var version = deb
            ? QueryPackage("/usr/bin/dpkg-deb", "--field", path, "Version")
            : QueryPackage("/usr/bin/rpm", "-qp", "--qf", "%{VERSION}", path);
        if (package.Length == 0 || !char.IsAsciiLetterOrDigit(package[0]) ||
            !package.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '+' or '_') ||
            version != release.Version.ToString() || !InstalledVersion(executable, package, current))
            throw new InvalidDataException("The update package does not match the running application's package and version.");
        return package;
    }

    private bool InstalledVersion(string executable, string package, Version version)
    {
        if (!File.Exists(executable)) return false;
        if (release.Extension == ".deb")
            return QueryPackage("/usr/bin/dpkg-query", "-S", executable) == package + ": " + executable &&
                QueryPackage("/usr/bin/dpkg-query", "-W", "-f=${db:Status-Status} ${Version}", package) == "installed " + version;
        return QueryPackage("/usr/bin/rpm", "-qf", "--qf", "%{NAME} %{VERSION}", executable) == package + " " + version;
    }

    internal void InstallLinuxPackage(string path, string executable, bool restart, Func<string, string[], int> run, Func<Version, bool> installed)
    {
        var deb = release.Extension == ".deb";
        var previous = path + ".previous" + release.Extension;
        var receipt = previous + ".signed";
        int InstallPackage(string package, bool rollback) => deb
            ? run("/usr/bin/pkexec", ["/usr/bin/apt-get", "-y", "--no-remove", rollback ? "--allow-downgrades" : "--no-allow-downgrades", "--reinstall", "install", package])
            : run("/usr/bin/pkexec", ["/usr/bin/dnf", "-y", rollback ? "downgrade" : "install", package]);

        var packageName = release.ApplicationId.ToLowerInvariant();
        var owned = packageName.Length != 0 && char.IsAsciiLetter(packageName[0]) &&
            packageName.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-') &&
            Path.GetDirectoryName(executable) == "/usr/lib/" + packageName &&
            File.Exists("/usr/bin/" + packageName);
        var exit = InstallPackage(path, false);
        if (exit == 0 && installed(release.Version))
        {
            // A single, re-verifiable previous package, never an unsigned fallback.
            File.Copy(path, previous, true);
            File.WriteAllBytes(receipt, signedFeed);
            Report(UpdateInstallationState.Installed, exit);
        }
        else if (exit == 126) Report(UpdateInstallationState.Cancelled, exit);
        else if (exit == 127) Report(UpdateInstallationState.Failed, exit);
        else
        {
            bool restored;
            if (File.Exists(previous) && new FileInfo(receipt) is { Exists: true, Length: <= 65536 })
            {
                try
                {
                    var backup = UpdateRelease.Verify(File.ReadAllBytes(receipt), publicKey, release.ApplicationId);
                    restored = backup.Version == current && backup.Extension == release.Extension && Matches(previous, backup) &&
                        InstallPackage(previous, true) == 0;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException
                    or InvalidDataException or JsonException or FormatException or InvalidOperationException or KeyNotFoundException or ArgumentException)
                {
                    // Corrupt or stale receipts must not authorize a rollback.
                    restored = false;
                }
            }
            else
            {
                // Only the framework's own package layout may request OS-managed repair.
                // A distribution repository or local OS package cache must supply this exact version.
                restored = owned && (deb
                    ? run("/usr/bin/pkexec", ["/usr/bin/apt-get", "-y", "--no-remove", "--reinstall", "install", packageName + "=" + current])
                    : run("/usr/bin/pkexec", ["/usr/bin/dnf", "-y", "reinstall", packageName + "-" + current + "-1"])) == 0;
            }
            Report(restored && installed(current) ? UpdateInstallationState.Recovered : UpdateInstallationState.Failed, exit);
        }
        if (restart && (installed(release.Version) || installed(current))) Start(executable);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    private void InstallImage(string path, string executable, bool restart)
    {
        var image = Environment.GetEnvironmentVariable("APPIMAGE");
        var mount = Environment.GetEnvironmentVariable("APPDIR");
        if (string.IsNullOrEmpty(image) || !Path.IsPathFullyQualified(image) ||
            string.IsNullOrEmpty(mount) || !Path.IsPathFullyQualified(mount) ||
            !executable.StartsWith(Path.TrimEndingDirectorySeparator(mount) + "/", StringComparison.Ordinal) ||
            !File.Exists(image) || new FileInfo(image).LinkTarget is not null)
            throw new InvalidOperationException("An installed, writable AppImage is required.");
        ReplaceImage(path, image, restart);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    internal void ReplaceImage(string path, string image, bool restart)
    {
        var staged = image + "." + Guid.NewGuid().ToString("N");
        var previous = staged + ".backup";
        try
        {
            File.Copy(path, staged);
            if (!Matches(staged, release)) throw new InvalidDataException("Staged AppImage checksum mismatch.");
            File.SetUnixFileMode(staged, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.Replace(staged, image, previous);
            try
            {
                Report(UpdateInstallationState.Installed, 0);
                if (restart) Start(image);
            }
            catch
            {
                File.Move(previous, image, true);
                Report(UpdateInstallationState.Recovered);
                if (restart) Start(image);
                return;
            }
            File.Delete(previous);
        }
        finally { File.Delete(staged); }
    }
}
