using System.Diagnostics;
using System.Text;
using NetWiv.Desktop;
using NetWiv.Desktop.Integration;
using NetWiv.Desktop.Windows;

internal static partial class Program
{
    private static DesktopAppIdentity ActivationIdentity(string identifier)
    {
        string command = Path.GetFullPath(Environment.GetCommandLineArgs()[0]);
        return new DesktopAppIdentity(identifier, "Owned activation fixture", Environment.ProcessPath!,
            string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "dotnet", StringComparison.OrdinalIgnoreCase) ? [command] : []);
    }

    private static int ForwardActivation(string[] args)
    {
        InstanceAdmission admission = SingleInstanceSession.StartOrForwardAsync(ActivationIdentity(args[1]),
            new LaunchActivation(args[3..], Environment.CurrentDirectory), args[2]).GetAwaiter().GetResult();
        if (admission.Forwarded) return 0;
        admission.Primary!.DisposeAsync().AsTask().GetAwaiter().GetResult();
        throw new InvalidOperationException("The owned activation child did not find its primary.");
    }

    private static void RunActivationScenario()
    {
        string directory = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "netwiv-owned-activation-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(directory);
        var identity = ActivationIdentity("org.netwiv.smoke.x" + Guid.NewGuid().ToString("N"));
        string file = Path.Combine(directory, "synthetic.nvtest");
        File.WriteAllText(file, "Synthetic activation target; never opened by the application.");
        SingleInstanceSession primary = SingleInstanceSession.StartOrForwardAsync(identity,
            new LaunchActivation([], directory), directory).GetAwaiter().GetResult().Primary
            ?? throw new InvalidOperationException("The owned activation primary was not admitted.");
        var activation = new SingleInstanceActivation(primary, new AppIntegrationDeclaration(
            protocols: ["netwiv-activation"], fileAssociations: [new(".nvtest", "application/x-netwiv-test")]));
        try
        {
            var builder = DesktopApplication.CreateBuilder(new WindowsDesktopBackend());
            builder.ExitOnLastWindowClose = false;
            builder.Lifecycles.Add(activation);
            using DesktopApplication app = builder.Build();
            Exception? failure = null;
            Task workflow = Task.CompletedTask;
            app.Run(session =>
            {
                var reopened = new TaskCompletionSource<DesktopWindow>(TaskCreationOptions.RunContinuationsAsynchronously);
                var opened = new TaskCompletionSource<IReadOnlyList<Uri>>(TaskCreationOptions.RunContinuationsAsynchronously);
                int reopenCount = 0;
                session.Reopened += () =>
                {
                    UiExecutionContext.RequireHostContext();
                    if (++reopenCount != 1 || session.Windows.Count != 0)
                    { reopened.TrySetException(new InvalidOperationException("Reopen was not delivered to a zero-window resident session.")); return; }
                    _ = RecreateAsync();
                    async Task RecreateAsync()
                    {
                        try { reopened.TrySetResult(await session.CreateWindowAsync(new WindowOptions { Id = "recreated", Visible = false }, ActivationPage())); }
                        catch (Exception error) { reopened.TrySetException(error); }
                    }
                };
                session.OpenedUrls += urls => { UiExecutionContext.RequireHostContext(); opened.TrySetResult(urls); };
                workflow = Task.Run(async () =>
                {
                    try
                    {
                        await session.WaitForStartupAsync().WaitAsync(TimeSpan.FromSeconds(10));
                        DesktopWindow initial = await session.CreateWindowAsync(new WindowOptions { Id = "initial-resident", Visible = false }, ActivationPage());
                        await initial.CloseAsync();
                        if (session.Windows.Count != 0 || session.State != DesktopSessionState.Running)
                            throw new InvalidOperationException("Closing the last native window stopped the resident session.");
                        await LaunchActivationChild(identity, directory, []);
                        DesktopWindow recreated = await reopened.Task.WaitAsync(TimeSpan.FromSeconds(15));
                        string first = "netwiv-activation://open/first", last = "netwiv-activation://open/last";
                        await LaunchActivationChild(identity, directory, [first, "synthetic.nvtest", last]);
                        IReadOnlyList<Uri> urls = await opened.Task.WaitAsync(TimeSpan.FromSeconds(10));
                        if (urls.Count != 3 || urls[0].AbsoluteUri != new Uri(first).AbsoluteUri
                            || urls[1].AbsoluteUri != new Uri(file).AbsoluteUri || urls[2].AbsoluteUri != new Uri(last).AbsoluteUri)
                            throw new InvalidOperationException("The native activation batch did not preserve declared URL/file order.");
                        if (reopenCount != 1 || session.Windows.Count != 1 || recreated.Id != "recreated")
                            throw new InvalidOperationException("URL delivery implicitly opened a file or created an extra window.");
                        await recreated.CloseAsync();
                    }
                    catch (Exception error) { failure = error; }
                    finally { await session.StopAsync(); }
                });
                return ValueTask.CompletedTask;
            });
            workflow.GetAwaiter().GetResult();
            if (failure is not null) throw failure;
        }
        finally
        {
            activation.DisposeAsync().AsTask().GetAwaiter().GetResult();
            foreach (string ownedFile in Directory.GetFiles(directory)) File.Delete(ownedFile);
            Directory.Delete(directory);
        }
    }

    private static WebViewOptions ActivationPage() => new()
    {
        ResourceHandler = (_, _) => ValueTask.FromResult(new ResourceResponse(200, "text/html", Encoding.UTF8.GetBytes("<!doctype html><title>Owned activation window</title>")))
    };

    private static async Task LaunchActivationChild(DesktopAppIdentity identity, string directory, string[] targets)
    {
        var start = identity.CreateStartInfo(new[] { "--activation-forward", identity.Identifier, directory }.Concat(targets));
        start.WorkingDirectory = directory;
        start.CreateNoWindow = true;
        using Process child = Process.Start(start) ?? throw new InvalidOperationException("The owned activation child did not start.");
        try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
        catch (TimeoutException) { child.Kill(); await child.WaitForExitAsync(); throw; }
        if (child.ExitCode != 0) throw new InvalidOperationException("The owned activation child failed with exit code " + child.ExitCode + ".");
    }
}
