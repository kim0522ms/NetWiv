using NetWiv.Desktop;

internal static class Program
{
    [STAThread]
    internal static int Main()
    {
        try
        {
            var metrics = new Measurements();
            var complete = new TaskCompletionSource<Dictionary<string, double>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var profile = Environment.GetEnvironmentVariable("NETWIV_BENCH_PROFILE") ?? throw new ArgumentException("Use the benchmark runner to supply a fresh profile.");
            DesktopSession? active = null;
            var builder = DesktopApplication.CreateBuilder(BenchmarkPlatform.CreateBackend());
            builder.ExitOnLastWindowClose = false;
            builder.Endpoints.Add("echo", BenchmarkJson.Default.String, BenchmarkJson.Default.String, (value, _, _) => ValueTask.FromResult(value));
            builder.Endpoints.Add("delay", BenchmarkJson.Default.Int32, BenchmarkJson.Default.Int32, async (milliseconds, _, cancellation) =>
            {
                await Task.Delay(milliseconds, cancellation).ConfigureAwait(false); return 0;
            });
            builder.Endpoints.Add("control", BenchmarkJson.Default.String, BenchmarkJson.Default.DictionaryStringDouble, (stage, _, _) => metrics.Control(stage, async i =>
            {
                var window = await active!.CreateWindowAsync(new WindowOptions { Id = "cycle" + i, Visible = false }, BenchmarkPlatform.CreateWebViewOptions(profile, "quiet.html", Resource));
                await window.CloseAsync();
            }));
            builder.Endpoints.Add("complete", BenchmarkJson.Default.DictionaryStringDouble, BenchmarkJson.Default.Int32, (value, _, _) =>
            {
                complete.TrySetResult(value); return ValueTask.FromResult(0);
            });
            builder.Endpoints.AddBinary("binary", BenchmarkJson.Default.Int32, (length, _, _) => ValueTask.FromResult<Stream>(new PatternStream(metrics, length)));
            builder.Endpoints.Add("failure", BenchmarkJson.Default.String, BenchmarkJson.Default.Int32, (value, _, _) =>
            {
                var error = new InvalidOperationException(value);
                complete.TrySetException(error);
                metrics.ShutdownReady.TrySetException(error);
                return ValueTask.FromResult(0);
            });
            foreach (var endpoint in new[] { "echo", "delay", "control", "complete", "binary", "failure" }) builder.Permissions.AllowLocal(endpoint);
            using var app = builder.Build();
            app.Run(async session =>
            {
                active = session;
                var main = await session.CreateWindowAsync(new WindowOptions { Width = 500, Height = 350 }, BenchmarkPlatform.CreateWebViewOptions(profile, "index.html", Resource));
                await BenchmarkPlatform.VerifyMainProfileAsync(main, profile);
                Console.WriteLine("BENCH_WINDOW");
                var guest = await complete.Task.WaitAsync(TimeSpan.FromMinutes(3));
                await main.CloseAsync();
                await metrics.Control("windowless", _ => ValueTask.CompletedTask);
                var shutdown = await session.CreateWindowAsync(new WindowOptions { Id = "shutdown", Width = 500, Height = 350, Visible = false }, BenchmarkPlatform.CreateWebViewOptions(profile, "shutdown.html", Resource));
                await metrics.ShutdownReady.Task.WaitAsync(TimeSpan.FromSeconds(30));
                Console.WriteLine("BENCH_SHUTDOWN_READY");
                metrics.Complete(guest);
                await shutdown.CloseAsync();
                await session.StopAsync();
            });
            return 0;
        }
        catch (Exception error) { var cause = error.GetBaseException(); Console.Error.WriteLine(cause.GetType().Name + ": " + cause.Message); return 1; }
    }

    private static ValueTask<ResourceResponse> Resource(ResourceRequest request, CancellationToken _)
        => ValueTask.FromResult(new ResourceResponse(200, request.Uri.AbsolutePath.EndsWith(".js", StringComparison.Ordinal) ? "text/javascript" : "text/html", Measurements.Asset(request.Uri.AbsolutePath, Adapter)));

    private const string Adapter = """
        import {connectDesktopClient, defineEndpoint, defineBinaryEndpoint} from '/sdk/index.js';
        const client = await connectDesktopClient();
        export const invoke = (endpoint, value) => client.invoke(defineEndpoint(endpoint), value);
        export const binary = length => client.binary(defineBinaryEndpoint('binary'), length, {bufferSize:2});
        export const creditBound = 2;
        """;
}
