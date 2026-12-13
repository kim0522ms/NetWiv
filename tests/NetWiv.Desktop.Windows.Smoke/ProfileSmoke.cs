using System.Diagnostics;
using System.Text;
using NetWiv.Desktop;
using NetWiv.Desktop.Windows;

internal static partial class Program
{
    private static WebViewOptions SharedProfileOptions(string directory) => new()
    {
        ProfileDirectory = directory,
        ResourceHandler = (_, _) => ValueTask.FromResult(new ResourceResponse(200, "text/html", Encoding.UTF8.GetBytes("<!doctype html><title>Owned shared profile</title>")))
    };

    private static void RunProfilePeer(string directory)
    {
        using DesktopApplication app = DesktopApplication.CreateBuilder(new WindowsDesktopBackend()).Build();
        app.Run(async session =>
        {
            try
            {
                DesktopWindow window = await session.CreateWindowAsync(new WindowOptions { Id = "profile-peer", Visible = false }, SharedProfileOptions(directory));
                await window.WebView.SetZoomAsync(1.1);
                Console.WriteLine("profile-peer-ready");
                await Task.Run(async () =>
                {
                    while (await Console.In.ReadLineAsync().ConfigureAwait(false) is { } command)
                    {
                        if (command == "stop") break;
                        if (command != "ping") throw new InvalidOperationException("Unexpected owned profile command.");
                        await window.SetTitleAsync("Owned profile peer is responsive").ConfigureAwait(false);
                        Console.WriteLine("profile-peer-alive");
                    }
                });
            }
            finally { await session.StopAsync(); }
        });
    }

    private static void RunSharedProfileScenario()
    {
        string directory = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "netwiv-owned-profile-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(directory);
        var start = ActivationIdentity("org.netwiv.profile-test").CreateStartInfo(["--profile-peer", directory]);
        start.CreateNoWindow = true;
        start.RedirectStandardInput = true;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        using Process peer = Process.Start(start) ?? throw new InvalidOperationException("The owned shared-profile peer did not start.");
        peer.StandardInput.AutoFlush = true;
        try
        {
            if (peer.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20)).GetAwaiter().GetResult() != "profile-peer-ready")
                throw new InvalidOperationException("The owned shared-profile peer did not become ready.");
            var builder = DesktopApplication.CreateBuilder(new WindowsDesktopBackend());
            builder.ExitOnLastWindowClose = false;
            using DesktopApplication app = builder.Build();
            var stopping = new Stopwatch();
            app.Run(async session =>
            {
                try
                {
                    DesktopWindow first = await session.CreateWindowAsync(new WindowOptions { Id = "profile-first", Visible = false }, SharedProfileOptions(directory));
                    DesktopWindow second = await session.CreateWindowAsync(new WindowOptions { Id = "profile-second", Visible = false }, SharedProfileOptions(directory));
                    var closing = Stopwatch.StartNew();
                    await first.CloseAsync();
                    await second.WebView.SetZoomAsync(1.2);
                    if (Math.Abs((await second.WebView.GetSnapshotAsync()).ZoomFactor - 1.2) > 0.0001)
                        throw new InvalidOperationException("Closing a shared-profile controller disrupted its sibling.");
                    closing.Stop();
                    // A surviving controller must still support new siblings after its source closed.
                    var third = await session.CreateWindowAsync(new WindowOptions { Id = "profile-third", Visible = false }, SharedProfileOptions(directory));
                    closing.Start();
                    await third.CloseAsync();
                    await second.WebView.SetZoomAsync(1.1);
                    await second.CloseAsync();
                    if (closing.Elapsed > TimeSpan.FromSeconds(4))
                        throw new InvalidOperationException("Window closure waited for a shared browser process to exit.");
                    await peer.StandardInput.WriteLineAsync("ping");
                    if (await peer.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)) != "profile-peer-alive")
                        throw new InvalidOperationException("Closing owned controllers disrupted an external profile owner.");
                }
                finally { stopping.Start(); await session.StopAsync(); }
            });
            // This process group belongs to another live host too. Releasing our own
            // persistent-profile objects must not wait for that host's browser to exit.
            if (stopping.Elapsed > TimeSpan.FromSeconds(3) || peer.HasExited || !Directory.Exists(directory))
                throw new InvalidOperationException("External profile sharing delayed shutdown or removed explicit data.");
            peer.StandardInput.WriteLine("ping");
            if (peer.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult() != "profile-peer-alive")
                throw new InvalidOperationException("The external profile owner stopped responding after our session exited.");
            peer.StandardInput.WriteLine("stop");
            peer.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
            if (peer.ExitCode != 0 || !Directory.Exists(directory))
                throw new InvalidOperationException("Orderly final profile-owner shutdown failed or removed explicit data.");
        }
        finally
        {
            if (!peer.HasExited)
            {
                try { peer.StandardInput.WriteLine("stop"); peer.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult(); }
                catch { if (!peer.HasExited) { peer.Kill(); peer.WaitForExit(); } }
            }
            // Persistent-profile deletion is fixture-owned work after both hosts exit;
            // it never extends the application's shutdown or touches other profiles.
            for (int attempt = 0; attempt < 100; attempt++)
            {
                try { Directory.Delete(directory, recursive: true); break; }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                if (attempt < 99) Thread.Sleep(100);
            }
        }
    }
}
