using System.Security.Cryptography;
using NetWiv.Desktop;

internal static class UpdaterTests
{
    private sealed class Server : HttpMessageHandler
    {
        public byte[] Feed = [];
        public byte[] Package = [1, 2, 3];
        public int Downloads;
        public int Failures;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var check = request.RequestUri!.AbsolutePath == "/feed";
            if (check && Failures-- > 0) return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));
            if (!check) Downloads++;
            return Task.FromResult(new HttpResponseMessage { Content = new ByteArrayContent(check ? Feed : Package) });
        }
    }

    private static void Expect<T>(Action operation) where T : Exception
    {
        try { operation(); }
        catch (T) { return; }
        throw new Exception($"Expected {typeof(T).Name}.");
    }

    public static void Manual()
    {
        Exercise(false);
        VerifyInstallationResults();
    }

    private static void VerifyInstallationResults()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var client = new HttpClient(new Server());
            var current = new Version(2, 0, 0);
            var updater = new DesktopUpdater("receipt", current, new Uri("https://example.invalid/feed"),
                key.ExportSubjectPublicKeyInfoPem(), client, directory.FullName, null);
            var result = Path.Combine(directory.FullName, Convert.ToHexString(SHA256.HashData("receipt"u8)) + ".result");
            if (updater.LastInstallation is not null) throw new Exception("No installation should be pending.");
            File.WriteAllText(result, "malformed|unknown|1");
            if (updater.LastInstallation is not null) throw new Exception("Invalid receipt was accepted.");
            foreach (var state in Enum.GetValues<UpdateInstallationState>())
            {
                DesktopUpdateInstaller.Write(result, new(current, state, 7));
                updater.ConfirmStartup();
                var expected = state == UpdateInstallationState.Installed ? UpdateInstallationState.Started : state;
                if (updater.LastInstallation != new UpdateInstallation(current, expected, 7))
                    throw new Exception("A startup acknowledgment changed an unrelated state.");
            }
            var other = new UpdateInstallation(new Version(3, 0, 0), UpdateInstallationState.Installed);
            DesktopUpdateInstaller.Write(result, other);
            updater.ConfirmStartup();
            if (updater.LastInstallation != other) throw new Exception("Wrong application version acknowledged.");

            var image = new UpdateRelease("receipt", "linux-x64", new Version(3, 0, 0),
                new Uri("https://example.invalid/demo.AppImage"), 3, Convert.ToHexString(SHA256.HashData(new byte[] { 1, 2, 3 })));
            var signed = image.Sign(key);
            Expect<InvalidDataException>(() => (image with { Rid = "win-x64" }).Sign(key));
            if (OperatingSystem.IsLinux())
            {
                VerifyLinuxRecovery(directory.FullName, key, image);
                var installer = new DesktopUpdateInstaller(result, current, image, key.ExportSubjectPublicKeyInfoPem(), signed);
                var package = Path.Combine(directory.FullName, "package");
                var target = Path.Combine(directory.FullName, "installed.AppImage");
                File.WriteAllBytes(package, [1, 2, 4]);
                File.WriteAllBytes(target, [9, 8, 7]);
                try { installer.ReplaceImage(package, target, false); throw new Exception("Tampered image was accepted."); }
                catch (InvalidDataException) { }
                if (!File.ReadAllBytes(target).SequenceEqual(new byte[] { 9, 8, 7 })) throw new Exception("Tampering replaced the image.");
                File.WriteAllBytes(package, [1, 2, 3]);
                installer.ReplaceImage(package, target, false);
                if (!File.ReadAllBytes(target).SequenceEqual(File.ReadAllBytes(package)) ||
                    !File.GetUnixFileMode(target).HasFlag(UnixFileMode.UserExecute) ||
                    updater.LastInstallation?.State != UpdateInstallationState.Installed)
                    throw new Exception("The replacement image is incomplete.");
            }
        }
        finally { directory.Delete(true); }
    }

    private static void VerifyLinuxRecovery(string directory, ECDsa key, UpdateRelease template)
    {
        foreach (var extension in new[] { ".deb", ".rpm" })
        {
            var release = template with { Url = new Uri("https://example.invalid/app" + extension) };
            var package = Path.Combine(directory, "package" + extension);
            File.WriteAllBytes(package, [1, 2, 3]);
            var result = package + ".result";
            var initial = new DesktopUpdateInstaller(result, new Version(2, 0, 0), release, key.ExportSubjectPublicKeyInfoPem(), release.Sign(key));
            initial.InstallLinuxPackage(package, package, false, (_, _) => 0, version => version == release.Version);
            var next = release with { Version = new Version(4, 0, 0) };
            var update = new DesktopUpdateInstaller(result, release.Version, next, key.ExportSubjectPublicKeyInfoPem(), next.Sign(key));
            var calls = 0;
            int Failure(string tool, string[] arguments)
            {
                if (tool != "/usr/bin/pkexec" || arguments[0] != (extension == ".deb" ? "/usr/bin/apt-get" : "/usr/bin/dnf"))
                    throw new Exception("Unexpected installation command.");
                calls++;
                return arguments[^1] == package ? 1 : 0;
            }
            update.InstallLinuxPackage(package, package, false, Failure, version => version == release.Version);
            if (calls != 2 || DesktopUpdateInstaller.Read(result)?.State != UpdateInstallationState.Recovered)
                throw new Exception("Signed recovery failed.");
            File.WriteAllBytes(package + ".previous" + extension, [9, 8, 7]);
            update.InstallLinuxPackage(package, package, false, Failure, version => version == release.Version);
            if (calls != 3 || DesktopUpdateInstaller.Read(result)?.State != UpdateInstallationState.Failed)
                throw new Exception("Modified backup executed.");
            File.WriteAllBytes(package + ".previous" + extension, [1, 2, 3]);
            File.WriteAllText(package + ".previous" + extension + ".signed", "{}");
            update.InstallLinuxPackage(package, package, false, Failure, version => version == release.Version);
            if (calls != 4 || DesktopUpdateInstaller.Read(result)?.State != UpdateInstallationState.Failed)
                throw new Exception("Invalid feed authorized recovery.");
            update.InstallLinuxPackage(package, package, false, (_, _) => 0, _ => false);
            if (DesktopUpdateInstaller.Read(result)?.State != UpdateInstallationState.Failed)
                throw new Exception("A package manager exit code alone falsely confirmed the installed version.");
            update.InstallLinuxPackage(package, package, false, (_, _) => 126, _ => false);
            if (DesktopUpdateInstaller.Read(result)?.State != UpdateInstallationState.Cancelled)
                throw new Exception("Package authorization cancellation was lost.");
        }
    }

    public static void Automatic() => Exercise(true);

    private static void Exercise(bool automatic)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var server = new Server();
            using var client = new HttpClient(server);
            var extension = OperatingSystem.IsWindows() ? ".exe" : OperatingSystem.IsMacOS() ? ".dmg" : ".deb";
            var release = new UpdateRelease("test", UpdateRelease.HostRid, new Version(2, 0),
                new Uri("https://example.invalid/package" + extension), 3, Convert.ToHexString(SHA256.HashData(server.Package)));
            if (automatic)
            {
                server.Feed = release.Sign(key);
                var previous = directory.CreateSubdirectory("old");
                var target = directory.CreateSubdirectory("current");
                var name = Convert.ToHexString(SHA256.HashData("test"u8)) + extension;
                foreach (var valid in new[] { false, true })
                {
                    File.WriteAllBytes(Path.Combine(previous.FullName, name), valid ? server.Package : [9, 9, 9]);
                    var migrated = new DesktopUpdater("test", new Version(1, 0), new Uri("https://example.invalid/feed"),
                        key.ExportSubjectPublicKeyInfoPem(), client, target.FullName, _ => { }, previous.FullName);
                    migrated.CheckForUpdatesAsync().GetAwaiter().GetResult();
                    if (server.Downloads != 1 || !File.ReadAllBytes(Path.Combine(target.FullName, name)).SequenceEqual(server.Package))
                        throw new Exception("Previous cache import must verify content before reuse.");
                    File.Delete(Path.Combine(target.FullName, name));
                }
                server.Downloads = 0;
            }
            var launches = 0;
            DesktopSession? running = null;
            var updater = new DesktopUpdater("test", new Version(1, 0), new Uri("https://example.invalid/feed"),
                key.ExportSubjectPublicKeyInfoPem(), client, directory.FullName, path =>
                {
                    if (running?.State != DesktopSessionState.Stopped || !File.ReadAllBytes(path).SequenceEqual(server.Package))
                        throw new Exception("Invalid handoff.");
                    launches++;
                })
            {
                CheckInterval = automatic ? TimeSpan.FromMilliseconds(50) : null,
                AutoDownload = automatic, AutoInstallOnQuit = automatic
            };
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var errors = 0;
            updater.StatusChanged += status =>
            {
                if (status.State == UpdateState.Downloaded) ready.TrySetResult();
                if (status.State == UpdateState.Error) errors++;
            };
            void Check() => updater.CheckForUpdatesAsync().GetAwaiter().GetResult();
            void Download() => updater.DownloadUpdateAsync().GetAwaiter().GetResult();
            if (automatic) server.Failures = 1;
            else
            {
                server.Feed = (release with { Version = new Version(1, 0) }).Sign(key);
                if (updater.CheckForUpdatesAsync().Result != null) throw new Exception("Accepted current version.");
                server.Feed = (release with { ApplicationId = "other" }).Sign(key);
                Expect<InvalidDataException>(Check);
                using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                server.Feed = release.Sign(other);
                Expect<CryptographicException>(Check);
                server.Feed = release.Sign(key);
                Check();
                if (server.Downloads != 0) throw new Exception("Unrequested download.");
                server.Package[0]++;
                Expect<InvalidDataException>(Download);
                server.Package[0]--;
                using var cancel = new CancellationTokenSource();
                void Cancel(UpdateStatus status) { if (status.BytesReceived != 0) cancel.Cancel(); }
                updater.StatusChanged += Cancel;
                Expect<OperationCanceledException>(() => updater.DownloadUpdateAsync(cancel.Token).GetAwaiter().GetResult());
                updater.StatusChanged -= Cancel;
                if (directory.EnumerateFiles().Any()) throw new Exception("Failed download retained.");
                Task.WhenAll(updater.DownloadUpdateAsync(), updater.DownloadUpdateAsync()).GetAwaiter().GetResult();
                if (server.Downloads != 3) throw new Exception("Repeated download.");
                updater.InstallOnExit();
                if (updater.Downloaded != release) throw new Exception("Manual update lost.");
            }
            server.Feed = release.Sign(key);
            var builder = DesktopApplication.CreateBuilder(new PumpBackend());
            builder.Updater = updater;
            using var app = builder.Build();
            app.Run(async session =>
            {
                running = session;
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(3));
                if (automatic) session.RequestStop();
                else updater.QuitAndInstall(session);
            });
            if (launches != 1 || (automatic && (errors != 1 || server.Downloads != 1))) throw new Exception("Update lifecycle failed.");
            if (automatic)
            {
                Check();
                if (server.Downloads != 1) throw new Exception("Verified cache was ignored.");
                File.WriteAllBytes(directory.EnumerateFiles().Single().FullName, [9, 9, 9]);
                Expect<InvalidDataException>(updater.InstallOnExit);
                if (launches != 1) throw new Exception("Tampered installer launched.");
            }
        }
        finally { directory.Delete(true); }
    }
}
