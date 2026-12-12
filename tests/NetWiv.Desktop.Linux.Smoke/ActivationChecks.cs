using System.Diagnostics;
using NetWiv.Desktop;
using NetWiv.Desktop.Integration;
using NetWiv.Desktop.Linux;

internal static class ActivationChecks
{
    internal static bool TryForward(string[] arguments)
    {
        if (arguments.Length < 3 || arguments[0] != "--synthetic-activation") return false;
        var identity = Identity(arguments[2]);
        var admission = SingleInstanceSession.StartOrForwardAsync(identity, new LaunchActivation(arguments[3..], Environment.CurrentDirectory), arguments[1]).GetAwaiter().GetResult();
        if (!admission.Forwarded)
        {
            admission.Primary?.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw new InvalidOperationException("The synthetic child did not reach its primary instance.");
        }
        return true;
    }
    internal static void Run()
    {
        var directory = Path.Combine(Path.GetTempPath(), "netwiv-activation-" + Guid.NewGuid().ToString("N"));
        var identity = Identity("org.netwiv.fixture" + Guid.NewGuid().ToString("N"));
        var primary = SingleInstanceSession.StartOrForwardAsync(identity, new LaunchActivation([], directory), directory).GetAwaiter().GetResult().Primary
            ?? throw new InvalidOperationException("The isolated activation fixture has no primary.");
        var activation = new SingleInstanceActivation(primary, new AppIntegrationDeclaration(protocols: ["netwiv-activation"],
            fileAssociations: [new(".nvtest", "application/x-netwiv-test")]));
        try
        {
            var backend = new LinuxDesktopBackend();
            var builder = DesktopApplication.CreateBuilder(backend); builder.ExitOnLastWindowClose = false;
            builder.Lifecycles.Add(activation);
            using var application = builder.Build();
            Task? checks = null;
            application.Run(session =>
            {
                var reopened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var opened = new TaskCompletionSource<IReadOnlyList<Uri>>(TaskCreationOptions.RunContinuationsAsynchronously);
                session.Reopened += () => reopened.TrySetResult();
                session.OpenedUrls += values => opened.TrySetResult(values);
                checks = Task.Run(async () =>
                {
                    try
                    {
                        await session.WaitForStartupAsync().WaitAsync(TimeSpan.FromSeconds(10));
                        var first = await session.CreateWindowAsync(new WindowOptions { Id = "resident-first", Width = 240, Height = 120 }, new WebViewOptions { Source = new Uri("about:blank") });
                        await first.CloseAsync();
                        if (session.State != DesktopSessionState.Running || session.Windows.Count != 0) throw new InvalidOperationException("Closing the resident app's last window stopped its native loop.");
                        await ForwardAsync(identity, directory, []); await reopened.Task.WaitAsync(TimeSpan.FromSeconds(10));
                        var recreated = await session.CreateWindowAsync(new WindowOptions { Id = "resident-recreated", Width = 240, Height = 120 }, new WebViewOptions { Source = new Uri("about:blank") });
                        await recreated.SetTitleAsync("Reopened synthetic native window"); await recreated.CloseAsync();
                        var file = Path.Combine(directory, "synthetic.nvtest"); await File.WriteAllTextAsync(file, "Synthetic activation");
                        var targets = new[] { "netwiv-activation://fixture/first", Path.GetFileName(file), "netwiv-activation://fixture/second" };
                        await ForwardAsync(identity, directory, targets);
                        var urls = await opened.Task.WaitAsync(TimeSpan.FromSeconds(10));
                        if (!urls.SequenceEqual(new[] { new Uri(targets[0]), new Uri(file), new Uri(targets[2]) }) || session.Windows.Count != 0)
                            throw new InvalidOperationException("Activation did not preserve one ordered URL/file batch in the resident app.");
                        await session.StopAsync();
                    }
                    catch { session.RequestStop(); throw; }
                });
                return ValueTask.CompletedTask; // Activation delivery waits until startup returns.
            });
            checks!.GetAwaiter().GetResult();
            if (!backend.IsNativeStateReleased || LinuxWindow.CallbackRootCount != 0) throw new InvalidOperationException("Resident activation shutdown retained GTK state.");
            Console.WriteLine("PASS: real child activation, resident reopen/window recreation and ordered URL/file batch");
        }
        finally
        {
            activation.DisposeAsync().AsTask().GetAwaiter().GetResult();
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }
    private static DesktopAppIdentity Identity(string identifier)
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("The fixture has no executable path.");
        var arguments = Path.GetFileNameWithoutExtension(executable) == "dotnet" ? new[] { Path.GetFullPath(Environment.GetCommandLineArgs()[0]) } : [];
        return new(identifier, "Synthetic activation", executable, arguments);
    }
    private static async Task ForwardAsync(DesktopAppIdentity identity, string directory, IReadOnlyList<string> targets)
    {
        var start = identity.CreateStartInfo(new[] { "--synthetic-activation", directory, identity.Identifier }.Concat(targets));
        start.WorkingDirectory = directory;
        using var child = Process.Start(start) ?? throw new InvalidOperationException("The owned activation child did not start.");
        try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)); }
        catch { if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); } throw; }
        if (child.ExitCode != 0) throw new InvalidOperationException("The owned activation child failed.");
    }
}
