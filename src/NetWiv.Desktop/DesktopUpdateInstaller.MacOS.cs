using System.Diagnostics;

namespace NetWiv.Desktop;

internal sealed partial class DesktopUpdateInstaller
{
    private static string BundleValue(string bundle, string key)
    {
        var start = new ProcessStartInfo("/usr/bin/plutil") { RedirectStandardOutput = true };
        foreach (var arg in new[] { "-extract", key, "raw", "-o", "-", Path.Combine(bundle, "Contents", "Info.plist") })
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("Could not inspect the application bundle.");
        var value = process.StandardOutput.ReadToEnd().TrimEnd('\r', '\n');
        process.WaitForExit();
        if (process.ExitCode != 0) throw new InvalidDataException("Missing application bundle identity.");
        return value;
    }

    internal void InstallMac(string path, string executable, bool restart)
    {
        var binary = new FileInfo(executable);
        var bundle = binary.Directory?.Parent?.Parent;
        if (bundle is null || bundle.Extension != ".app" || bundle.LinkTarget is not null ||
            binary.Directory!.Name != "MacOS" || binary.Directory.Parent!.Name != "Contents" ||
            BundleValue(bundle.FullName, "CFBundleIdentifier") != release.ApplicationId ||
            BundleValue(bundle.FullName, "CFBundleExecutable") != binary.Name)
            throw new InvalidOperationException("Automatic installation requires the matching installed app bundle.");

        var stage = Path.Combine(bundle.Parent!.FullName, ".update-" + Guid.NewGuid().ToString("N"));
        var staged = Path.Combine(stage, "replacement.app");
        var backup = Path.Combine(stage, "original.app");
        try
        {
            try { Directory.CreateDirectory(stage); }
            catch (Exception error) when (error is UnauthorizedAccessException or IOException)
            {
                Manual();
                return;
            }
            var mount = Path.Combine(stage, "volume");
            if (Run("/usr/bin/hdiutil", "attach", "-readonly", "-nobrowse", "-noautoopen", "-mountpoint", mount, path) != 0)
                throw new InvalidDataException("Could not mount the update disk image.");
            try
            {
                var source = Directory.EnumerateDirectories(mount, "*.app").Single();
                if (new DirectoryInfo(source).LinkTarget is not null ||
                    Run("/usr/bin/ditto", source, staged) != 0 ||
                    Run("/usr/bin/codesign", "--verify", "--deep", "--strict", staged) != 0 ||
                    BundleValue(staged, "CFBundleIdentifier") != release.ApplicationId ||
                    BundleValue(staged, "CFBundleShortVersionString") != release.Version.ToString() ||
                    BundleValue(staged, "CFBundleExecutable") != binary.Name)
                    throw new InvalidDataException("The staged application does not match the signed update.");
            }
            finally
            {
                if (Run("/usr/bin/hdiutil", "detach", mount) != 0)
                    throw new IOException("Could not unmount the update disk image.");
            }

            try { Directory.Move(bundle.FullName, backup); }
            catch (UnauthorizedAccessException) { Manual(); return; }
            try
            {
                Directory.Move(staged, bundle.FullName);
                Report(UpdateInstallationState.Installed, 0);
                if (restart) Start(executable);
            }
            catch
            {
                if (Directory.Exists(bundle.FullName)) Directory.Move(bundle.FullName, staged);
                Directory.Move(backup, bundle.FullName);
                Report(UpdateInstallationState.Recovered);
                if (restart) Start(executable);
                return;
            }
            Directory.Delete(backup, true);
        }
        finally
        {
            // Never recurse into a mounted volume or discard a backup when restoration failed.
            if (Directory.Exists(staged)) Directory.Delete(staged, true);
            if (Directory.Exists(stage) && !Directory.EnumerateFileSystemEntries(stage).Any()) Directory.Delete(stage);
        }

        void Manual()
        {
            var exit = Run("/usr/bin/open", path);
            Report(exit == 0 ? UpdateInstallationState.ManualInstallRequired : UpdateInstallationState.Failed, exit);
        }
    }
}
