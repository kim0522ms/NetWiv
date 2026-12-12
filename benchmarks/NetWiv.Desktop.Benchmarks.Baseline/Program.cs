using System.Text.Json;
using NetWiv;
using NetWiv.Platform.Desktop;
using NetWiv.Runtime;

internal static class Program
{
    [STAThread]
    internal static int Main()
    {
        try
        {
            var failureCode = 0;
            var metrics = new Measurements();
            var profile = Environment.GetEnvironmentVariable("NETWIV_BENCH_PROFILE") ?? throw new ArgumentException("Use the benchmark runner to supply a fresh profile.");
            var windowConfig = BaselineProfile.MainWindowConfig(profile);
            var runtime = new DesktopRuntime();
            var builder = new Builder().UseRuntime(runtime).ExitOnLastWindowClose(false)
                .Window("main", "NetWiv benchmark", "index.html", 500, 350, windowConfig)
                .Setup(_ => { BaselineProfile.VerifyMainProfile(profile); Console.WriteLine("BENCH_WINDOW"); })
                .ResolveAssets(request => new AssetResponse(200, request.Uri.AbsolutePath.EndsWith(".js", StringComparison.Ordinal) ? "text/javascript" : "text/html", Measurements.Asset(request.Uri.AbsolutePath, Adapter)))
                .AppCommandManifest("echo", "delay", "control", "complete", "binary", "failure")
                .Capability(new("benchmark", ["allow-echo", "allow-delay", "allow-control", "allow-complete", "allow-binary", "allow-failure"], Windows: ["main", "shutdown"]))
                .RegisterCommand("echo", (_, value, _) => ValueTask.FromResult(value.GetProperty("value").Clone()))
                .RegisterCommand("delay", async (_, value, cancellation) => { await Task.Delay(value.GetProperty("value").GetInt32(), cancellation).ConfigureAwait(false); return JsonValue.Null; })
                .RegisterCommand("control", async (context, value, _) => JsonSerializer.SerializeToElement(await metrics.Control(value.GetProperty("value").GetString()!, async i =>
                {
                    var child = await BaselineProfile.Configure(new WebviewWindowBuilder(context.App, "cycle" + i).Url("quiet.html").Visible(false), profile).BuildAsync();
                    await child.DestroyAsync();
                }), BenchmarkJson.Default.DictionaryStringDouble))
                .RegisterCommand("complete", async (context, value, _) =>
                {
                    var guest = value.GetProperty("value").Deserialize(BenchmarkJson.Default.DictionaryStringDouble)!;
                    await context.App.GetWebviewWindow("main")!.DestroyAsync();
                    await metrics.Control("windowless", _ => ValueTask.CompletedTask);
                    var shutdown = await BaselineProfile.Configure(new WebviewWindowBuilder(context.App, "shutdown").Url("shutdown.html").InnerSize(500, 350).Visible(false), profile).BuildAsync();
                    await metrics.ShutdownReady.Task.WaitAsync(TimeSpan.FromSeconds(30));
                    Console.WriteLine("BENCH_SHUTDOWN_READY");
                    metrics.Complete(guest);
                    await shutdown.DestroyAsync();
                    context.App.Exit();
                    return JsonValue.Null;
                })
                .RegisterCommand("failure", (context, value, _) => { Volatile.Write(ref failureCode, 1); Console.Error.WriteLine(value.GetProperty("value").GetString()); context.App.Exit(1); return ValueTask.FromResult(JsonValue.Null); })
                .InvokeHandler(registry => registry.RegisterResponse("binary", (_, _, _) =>
                {
                    var bytes = new byte[Measurements.ChunkBytes]; Array.Fill(bytes, (byte)90);
                    Interlocked.Add(ref metrics.BinaryReadBytes, bytes.Length);
                    return ValueTask.FromResult(RuntimeInvokeResponse.FromBinary(bytes));
                }));
            using var app = builder.Build();
            app.Run();
            return Volatile.Read(ref failureCode);
        }
        catch (Exception error) { var cause = error.GetBaseException(); Console.Error.WriteLine(cause.GetType().Name + ": " + cause.Message); return 1; }
    }

    private const string Adapter = """
        export const invoke = (endpoint, value) => window.__TAURI_INTERNALS__.invoke(endpoint, {value});
        export async function* binary(length) {
          for (let offset=0; offset<length; offset+=48*1024) {
            const value = await invoke('binary',0);
            yield value instanceof ArrayBuffer ? new Uint8Array(value) : Uint8Array.from(value);
          }
        }
        export const creditBound = 2;
        """;
}

[System.Text.Json.Serialization.JsonSerializable(typeof(Dictionary<string, string>))]
internal partial class BaselineJson : System.Text.Json.Serialization.JsonSerializerContext;
