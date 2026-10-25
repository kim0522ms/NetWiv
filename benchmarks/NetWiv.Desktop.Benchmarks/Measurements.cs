using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

internal sealed class Measurements
{
    internal const int ChunkBytes = 48 * 1024;
    internal static string? AdapterSuffix = null;
    internal static Func<ValueTask>? ForegroundPreflight = null;
    private readonly Dictionary<string, double> metrics = new(StringComparer.Ordinal);
    private long allocated;
    internal long BinaryReadBytes;
    internal readonly TaskCompletionSource ShutdownReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal static string Read(string name)
    {
        using var source = typeof(Measurements).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException("Missing benchmark asset.");
        using var reader = new StreamReader(source);
        return reader.ReadToEnd();
    }

    internal static byte[] Asset(string path, string adapter)
    {
        if (path == "/adapter.js") return Encoding.UTF8.GetBytes(AdapterSuffix is { Length: > 0 } suffix ? adapter + suffix : adapter);
        if (path == "/workload.js") return Encoding.UTF8.GetBytes(Read("workload.js"));
        if (path == "/tail-diagnostics.js") return Encoding.UTF8.GetBytes(Read("tail-diagnostics.js"));
        if (path.StartsWith("/sdk/", StringComparison.Ordinal)) return Encoding.UTF8.GetBytes(Read(path[1..]));
        if (path == "/quiet.html") return Encoding.UTF8.GetBytes("<!doctype html><title>Lifecycle</title>");
        if (path == "/shutdown.html") return Encoding.UTF8.GetBytes("""
            <!doctype html><title>Shutdown</title><script type="module">
            import {invoke} from '/adapter.js';
            try {
              if (await invoke('echo','shutdown') !== 'shutdown') throw new Error('Shutdown echo mismatch.');
              await invoke('control','shutdown_ready');
            } catch (error) { await invoke('failure',String(error)); }
            </script>
            """);
        return Encoding.UTF8.GetBytes(Environment.GetEnvironmentVariable("NETWIV_BENCH_TAIL_DIAGNOSTIC") == "1"
            ? "<!doctype html><title>NetWiv benchmark</title><script type=module src='/workload.js?tail-diagnostic=1'></script>"
            : "<!doctype html><title>NetWiv benchmark</title><script type=module src='/workload.js'></script>");
    }

    internal async ValueTask<Dictionary<string, double>> Control(string stage, Func<int, ValueTask> lifecycle)
    {
        if (stage.StartsWith("phase:", StringComparison.Ordinal))
        {
            Console.WriteLine("BENCH_STAGE " + stage[6..]);
            return new();
        }
        switch (stage)
        {
            case "foreground_preflight":
                await (ForegroundPreflight ?? throw new InvalidOperationException("No benchmark foreground preflight is configured."))();
                break;
            case "ready":
                Console.WriteLine("BENCH_MODE " + (System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported ? "managed" : "aot"));
                Console.WriteLine("BENCH_RUNTIME " + Environment.Version);
                Console.WriteLine("BENCH_ENGINE " + BenchmarkEngine.Version);
                Console.WriteLine("BENCH_MEMORY " + BenchmarkMemory.MetricSuffix);
                break;
            case "acknowledged":
                Console.WriteLine("BENCH_READY");
                break;
            case "shutdown_ready": ShutdownReady.TrySetResult(); break;
            case "begin": allocated = GC.GetTotalAllocatedBytes(precise: true); break;
            case "end": return new() { ["allocated_bytes"] = GC.GetTotalAllocatedBytes(precise: true) - allocated };
            case "read": return new() { ["read_bytes"] = Interlocked.Read(ref BinaryReadBytes) };
            case "idle":
            case "windowless":
                Console.WriteLine("BENCH_STAGE " + stage);
                using (var process = Process.GetCurrentProcess())
                {
                    var cpu = process.TotalProcessorTime;
                    var clock = Stopwatch.StartNew();
                    await Task.Delay(3000);
                    process.Refresh();
                    metrics["parent_" + stage + "_cpu_pct_one_core"] = (process.TotalProcessorTime - cpu).TotalMilliseconds / clock.Elapsed.TotalMilliseconds * 100;
                    metrics["parent_" + stage + "_" + BenchmarkMemory.MetricSuffix] = BenchmarkMemory.ReadBytes();
                }
                break;
            case "lifecycle":
                Console.WriteLine("BENCH_STAGE lifecycle_collect_before");
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                metrics["parent_lifecycle_start_" + BenchmarkMemory.MetricSuffix] = BenchmarkMemory.ReadBytes();
                metrics["parent_lifecycle_start_managed_bytes"] = GC.GetTotalMemory(false);
                var elapsed = Stopwatch.StartNew();
                for (var i = 0; i < 15; i++)
                {
                    Console.WriteLine("BENCH_STAGE lifecycle_window_" + i);
                    await lifecycle(i);
                    if (i == 4) metrics["parent_lifecycle_five_" + BenchmarkMemory.MetricSuffix] = BenchmarkMemory.ReadBytes();
                }
                metrics["lifecycle_ms_per_window"] = elapsed.Elapsed.TotalMilliseconds / 15;
                await Task.Delay(1000);
                Console.WriteLine("BENCH_STAGE lifecycle_collect_after");
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                metrics["parent_lifecycle_end_" + BenchmarkMemory.MetricSuffix] = BenchmarkMemory.ReadBytes();
                metrics["parent_lifecycle_end_managed_bytes"] = GC.GetTotalMemory(false);
                break;
            default: throw new ArgumentException("Unknown benchmark stage.");
        }
        return new();
    }

    internal void Complete(Dictionary<string, double> guest)
    {
        foreach (var (key, value) in guest)
        {
            if (!double.IsFinite(value)) throw new InvalidOperationException("Invalid measurement.");
            metrics.Add(key, value);
        }
        Console.WriteLine("BENCH_RESULT " + JsonSerializer.Serialize(metrics, BenchmarkJson.Default.DictionaryStringDouble));
    }
}

[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(Dictionary<string, double>))]
internal partial class BenchmarkJson : JsonSerializerContext;

internal sealed class PatternStream(Measurements measurements, int length) : Stream
{
    private readonly int totalLength = length;
    private int remaining = length;
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => totalLength;
    public override long Position { get => totalLength - remaining; set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count)
    {
        var size = Math.Min(count, remaining);
        buffer.AsSpan(offset, size).Fill(90);
        remaining -= size;
        Interlocked.Add(ref measurements.BinaryReadBytes, size);
        return size;
    }
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var size = Math.Min(buffer.Length, remaining);
        buffer.Span[..size].Fill(90);
        remaining -= size;
        Interlocked.Add(ref measurements.BinaryReadBytes, size);
        return ValueTask.FromResult(size);
    }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
