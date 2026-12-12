using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

internal static class Program
{
    private static string? expectedEngine;
    private static string? expectedMode;
    private static string? expectedRuntime;
    private static string? expectedDisplay;
    private static string? expectedMemory;
    private static bool tailDiagnostic;
    private static async Task<int> Main(string[] args)
    {
        try { return await RunMain(args); }
        catch (Exception error) { Console.Error.WriteLine(error.GetType().Name + ": " + error.Message); return 1; }
    }

    private static async Task<int> RunMain(string[] args)
    {
        if (args.Length > 0 && args[0] == "--tail-diagnostic")
        {
            tailDiagnostic = true; args = args[1..];
            Console.WriteLine("Supplemental tail diagnosis; original frozen comparison and review flags remain unchanged.");
        }
        if (args is ["--self-test"]) return SelfTest();
        if (args is ["--validate", var executable])
        {
            await RunAsync(Path.GetFullPath(executable));
            Console.WriteLine("PASS native benchmark fixture; functional validation only, timings discarded.");
            return 0;
        }
        if (args is ["--validate", var baselineExecutable, var replacementExecutable])
        {
            Console.WriteLine("Validating baseline native fixture.");
            await RunAsync(Path.GetFullPath(baselineExecutable));
            Console.WriteLine("Validating replacement native fixture.");
            await RunAsync(Path.GetFullPath(replacementExecutable));
            Console.WriteLine("PASS both native benchmark fixtures; functional validation only, timings discarded.");
            return 0;
        }
        var diagnostic = args.Length > 0 && args[0] == "--diagnose";
        if (diagnostic) args = args[1..];
        if (args.Length is not (2 or 3) || !File.Exists(args[0]) || !File.Exists(args[1]))
        {
            Console.Error.WriteLine("Usage: runner [--tail-diagnostic] [--diagnose] <baseline-executable> <replacement-executable> [trials>=5; diagnostic>=2]");
            return 2;
        }
        var trials = args.Length == 3 ? int.Parse(args[2], CultureInfo.InvariantCulture) : 5;
        if (trials < (diagnostic ? 2 : 5)) throw new ArgumentOutOfRangeException(nameof(args), "At least five measured trials (two for diagnosis) are required.");
        if (diagnostic) Console.WriteLine("Diagnostic comparison only: fewer trials do not establish final performance acceptance.");
        Console.WriteLine($"Native {(OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "macOS" : "Linux")}; same synthetic assets/payloads; fresh profile each process; filesystem/engine caches warm after discarded startup trial.");
        Console.WriteLine("Memory/CPU/allocations cover the parent only; browser processes and native allocations are excluded from GC allocation counts.");
        Console.WriteLine(OperatingSystem.IsWindows()
            ? "Parent private memory is Windows private committed bytes. Compare only within this OS."
            : OperatingSystem.IsMacOS() ? "Parent memory is Mach phys_footprint, not private committed bytes. Compare only within this OS."
            : "Parent private memory is Linux private resident bytes from self smaps_rollup. Compare only within this OS.");
        Console.WriteLine("Binary: equal 192 MiB fast and 6 MiB slow data in 48 KiB chunks; baseline demand-pulls invoke responses; replacement uses credit stream (capacity two).");
        var baseline = new List<Dictionary<string, double>>();
        var replacement = new List<Dictionary<string, double>>();
        for (var i = -1; i < trials; i++)
        {
            foreach (var lane in i % 2 == 0 ? new[] { 1, 0 } : new[] { 0, 1 })
            {
                var result = await RunAsync(Path.GetFullPath(args[lane]));
                if (i >= 0) (lane == 0 ? baseline : replacement).Add(result);
                Console.WriteLine($"{(i < 0 ? "warmup" : "trial " + (i + 1))} {(lane == 0 ? "baseline" : "replacement")} complete");
                foreach (var (key, value) in result.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                    Console.WriteLine(FormattableString.Invariant($"  {key}={value:R}"));
            }
        }
        Console.WriteLine("Metric | baseline median [min,max] | replacement median [min,max] | ratio");
        var severe = false;
        foreach (var key in baseline[0].Keys.Order(StringComparer.Ordinal))
        {
            var oldValues = baseline.Select(x => x[key]).Order().ToArray();
            var newValues = replacement.Select(x => x[key]).Order().ToArray();
            var before = Median(oldValues); var after = Median(newValues);
            var ratio = before == 0 ? double.NaN : after / before;
            Console.WriteLine(FormattableString.Invariant($"{key} | {before:F3} [{oldValues[0]:F3},{oldValues[^1]:F3}] | {after:F3} [{newValues[0]:F3},{newValues[^1]:F3}] | {ratio:F3}"));
            if (Severe(key, oldValues, newValues))
            {
                severe = true;
                Console.WriteLine("REVIEW: repeated severe regression: " + key);
            }
        }
        Console.WriteLine(severe ? "REVIEW_REQUIRED: redesign or repeat controlled trials after resolving the regression." : "No severe regression crossed the configured repeatability and absolute-floor thresholds.");
        return severe ? 3 : 0;
    }

    private static async Task<Dictionary<string, double>> RunAsync(string executable)
    {
        var profileRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "netwiv-benchmark"));
        Directory.CreateDirectory(profileRoot);
        var profile = Path.Combine(profileRoot, Guid.NewGuid().ToString("N"));
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        start.Environment["NETWIV_BENCH_PROFILE"] = profile;
        start.Environment.Remove("NETWIV_BENCH_TAIL_DIAGNOSTIC");
        if (tailDiagnostic) start.Environment["NETWIV_BENCH_TAIL_DIAGNOSTIC"] = "1";
        using var process = new Process { StartInfo = start };
        var publishedBytes = Directory.EnumerateFiles(PublishedDirectory(executable), "*", SearchOption.AllDirectories)
            .Where(file => !file.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase)).Sum(file => new FileInfo(file).Length);
        var watch = Stopwatch.StartNew();
        if (!process.Start()) throw new InvalidOperationException("Could not launch benchmark.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var errors = process.StandardError.ReadToEndAsync(deadline.Token);
        Dictionary<string, double>? result = null;
        double? window = null, ready = null, resultReceived = null;
        var shutdownReady = false;
        var memoryReported = false;
        Exception? runFailure = null;
        try
        {
            while (await process.StandardOutput.ReadLineAsync(deadline.Token) is { } line)
            {
                if (line == "BENCH_WINDOW") window = watch.Elapsed.TotalMilliseconds;
                else if (line == "BENCH_READY") ready = watch.Elapsed.TotalMilliseconds;
                else if (line == "BENCH_SHUTDOWN_READY") shutdownReady = true;
                else if (line.StartsWith("BENCH_STAGE ", StringComparison.Ordinal)) Console.WriteLine(line);
                else if (line.StartsWith("BENCH_ENGINE ", StringComparison.Ordinal))
                {
                    var engine = line[13..];
                    if (expectedEngine is not null && expectedEngine != engine) throw new InvalidOperationException("Exact browser engine versions differ.");
                    if (expectedEngine is null) Console.WriteLine("Browser runtime " + engine);
                    expectedEngine = engine;
                }
                else if (line.StartsWith("BENCH_MODE ", StringComparison.Ordinal))
                {
                    var mode = line[11..];
                    if (expectedMode is not null && expectedMode != mode) throw new InvalidOperationException("Managed and AOT binaries must be measured in separate comparisons.");
                    if (expectedMode is null) Console.WriteLine("Deployment mode " + mode);
                    expectedMode = mode;
                }
                else if (line.StartsWith("BENCH_RUNTIME ", StringComparison.Ordinal))
                {
                    var runtime = line[14..];
                    if (expectedRuntime is not null && expectedRuntime != runtime) throw new InvalidOperationException(".NET runtime versions differ.");
                    if (expectedRuntime is null) Console.WriteLine(".NET runtime " + runtime);
                    expectedRuntime = runtime;
                }
                else if (line.StartsWith("BENCH_DISPLAY ", StringComparison.Ordinal))
                {
                    var display = line[14..];
                    if (expectedDisplay is not null && expectedDisplay != display) throw new InvalidOperationException("Native display backends differ.");
                    if (expectedDisplay is null) Console.WriteLine("Native display " + display);
                    expectedDisplay = display;
                }
                else if (line.StartsWith("BENCH_MEMORY ", StringComparison.Ordinal))
                {
                    var memory = line[13..];
                    var required = OperatingSystem.IsMacOS() ? "physical_footprint_bytes" : "private_bytes";
                    if (memory != required || expectedMemory is not null && expectedMemory != memory)
                        throw new InvalidOperationException("Parent memory counters differ or are incorrectly labelled for this OS.");
                    if (expectedMemory is null) Console.WriteLine("Parent memory counter " + memory);
                    expectedMemory = memory;
                    memoryReported = true;
                }
                else if (line.StartsWith("BENCH_RESULT ", StringComparison.Ordinal))
                {
                    if (!shutdownReady) throw new InvalidOperationException("The final live WebView was not ready before the shutdown measurement.");
                    if (!memoryReported) throw new InvalidOperationException("The parent memory counter was not reported.");
                    result = JsonSerializer.Deserialize(line[13..], RunnerJson.Default.DictionaryStringDouble);
                    if (result is not null) ValidateAllocations(result);
                    if (tailDiagnostic && result is not null) ValidateTailDiagnostics(result);
                    resultReceived = watch.Elapsed.TotalMilliseconds;
                }
            }
            await process.WaitForExitAsync(deadline.Token);
            var error = await errors;
            if (process.ExitCode != 0 || result is null || ready is null || window is null)
                throw new InvalidOperationException("Native benchmark failed or did not complete. " + error);
            result.Add("startup_window_ms", window.Value);
            result.Add("startup_authorized_ipc_ms", ready.Value);
            result.Add("shutdown_after_result_ms", watch.Elapsed.TotalMilliseconds - resultReceived!.Value);
            result.Add("published_bytes_excluding_symbols", publishedBytes);
            if (OperatingSystem.IsMacOS()) ValidateMacVisibility(result);
            return result;
        }
        catch (Exception error) { runFailure = error; throw; }
        finally
        {
            // Only terminate the child this runner created, on failure/timeout.
            if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
            if (!profile.StartsWith(profileRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal)) throw new InvalidOperationException("Invalid owned profile path.");
            if (OperatingSystem.IsMacOS())
            {
                try { await RemoveNamedProfileAsync(executable, Path.GetFileName(profile)); }
                catch (Exception cleanupFailure)
                {
                    if (runFailure is not null) throw new AggregateException("Benchmark child failure and owned named-profile cleanup failure.", runFailure, cleanupFailure);
                    throw;
                }
            }
            for (var i = 0; i < 30 && Directory.Exists(profile); i++)
            {
                try { Directory.Delete(profile, recursive: true); }
                catch (IOException) { await Task.Delay(500); }
                catch (UnauthorizedAccessException) { await Task.Delay(500); }
            }
            if (Directory.Exists(profile)) throw OwnedProfileCleanupFailure(runFailure);
        }
    }

    private static string PublishedDirectory(string executable)
    {
        var directory = Path.GetDirectoryName(executable)!;
        if (!OperatingSystem.IsMacOS()) return directory;
        var native = new DirectoryInfo(directory);
        var contents = native.Parent;
        var bundle = contents?.Parent;
        if (native.Name != "MacOS" || contents?.Name != "Contents" || bundle?.Extension != ".app")
            throw new InvalidOperationException("macOS benchmark executables must run directly from an identified .app/Contents/MacOS bundle.");
        return bundle.FullName;
    }

    private static async Task RemoveNamedProfileAsync(string executable, string profileId)
    {
        if (!Guid.TryParseExact(profileId, "N", out _)) throw new InvalidOperationException("Invalid owned named-profile identity.");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("--cleanup-profile"); start.ArgumentList.Add(profileId);
        using var helper = new Process { StartInfo = start };
        if (!helper.Start()) throw new InvalidOperationException("Could not start owned named-profile cleanup.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var output = helper.StandardOutput.ReadToEndAsync(deadline.Token);
        var errors = helper.StandardError.ReadToEndAsync(deadline.Token);
        try
        {
            await helper.WaitForExitAsync(deadline.Token);
            await output;
            var error = await errors;
            if (helper.ExitCode != 0) throw new IOException("Owned named-profile cleanup failed; this run is invalid. " + error);
        }
        finally
        {
            // Bound only this cleanup helper; never terminate a browser to force store removal.
            if (!helper.HasExited) { helper.Kill(); await helper.WaitForExitAsync(); }
        }
    }

    private static Exception OwnedProfileCleanupFailure(Exception? runFailure)
    {
        var cleanupFailure = new IOException("Owned temporary benchmark profile cleanup failed after the 15-second post-exit retry window; this run is invalid.");
        return runFailure is null ? cleanupFailure : new AggregateException("Benchmark child failure and owned profile cleanup failure.", runFailure, cleanupFailure);
    }

    private static void ValidateAllocations(Dictionary<string, double> metrics)
    {
        double Read(string key) => metrics.TryGetValue(key, out var value) && double.IsFinite(value) && value >= 0
            ? value : throw new InvalidOperationException("Missing or invalid benchmark metric: " + key);
        void Equal(string key, double expected)
        {
            if (Math.Abs(Read(key) - expected) > Math.Max(.01, expected * 1e-9))
                throw new InvalidOperationException("Benchmark allocation denominator or workload differs: " + key);
        }
        foreach (var (name, count) in new[] { ("small_1k", 1500), ("large_256k", 100) })
        {
            Equal(name + "_operations", count);
            Equal(name + "_parent_allocated_bytes_per_op", Read(name + "_parent_allocated_bytes") / count);
        }
        foreach (var (name, chunks) in new[] { ("binary_192m", 4096), ("slow_binary_6m", 128) })
        {
            var bytes = chunks * 48 * 1024;
            Equal(name + "_chunks", chunks);
            Equal(name + "_delivered_bytes", bytes);
            var allocation = Read(name + "_parent_allocated_bytes");
            Equal(name + "_parent_allocated_bytes_per_chunk", allocation / chunks);
            Equal(name + "_parent_allocated_bytes_per_mib", allocation / (bytes / 1048576.0));
        }
    }

    private static void ValidateMacVisibility(Dictionary<string, double> metrics)
    {
        foreach (var key in new[] { "document_visible", "slow_document_visible" })
            if (!metrics.TryGetValue(key, out var visible) || visible != 1)
                throw new InvalidOperationException("The macOS benchmark did not retain a visible main document at " + key + "; this run is invalid.");
    }

    private static void ValidateTailDiagnostics(Dictionary<string, double> metrics)
    {
        if (!metrics.TryGetValue("diagnostic_binary_block16_count", out var blocks) || blocks != 256
            || !metrics.TryGetValue("diagnostic_timer_probe_calls", out var calls) || !double.IsFinite(calls) || calls < 1 || calls > 100000)
            throw new InvalidOperationException("Both adapters must provide the rebuilt supplemental tail diagnostics.");
    }

    private static double Median(double[] sorted) => sorted.Length % 2 == 0
        ? (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2 : sorted[sorted.Length / 2];

    private static bool Severe(string key, double[] baseline, double[] replacement)
    {
        double floor;
        var inverse = key.EndsWith("_per_sec", StringComparison.Ordinal);
        if (key.Contains("_private_bytes", StringComparison.Ordinal) || key.Contains("_physical_footprint_bytes", StringComparison.Ordinal)) floor = 32 * 1024 * 1024;
        else if (key.Contains("cpu_pct", StringComparison.Ordinal)) floor = 2;
        else if (key.EndsWith("_ms", StringComparison.Ordinal)) floor = key.StartsWith("startup_", StringComparison.Ordinal) || key.StartsWith("shutdown_", StringComparison.Ordinal) ? 100 : 1;
        else if (inverse) floor = 0;
        else return false;
        var before = Median(baseline); var after = Median(replacement);
        // performance.now() subtraction can put an exact timer-quantum boundary a few
        // floating-point units below its floor. This is one nanosecond for an ms metric,
        // not rounding to the browser's one-millisecond timer resolution.
        const double numericTolerance = 1e-6;
        bool Crosses(double candidate) => candidate + numericTolerance >= before * 2
            && candidate - before + numericTolerance >= floor;
        // A median alone is insufficient: at least 80% of replacement trials must cross the threshold.
        return inverse ? after < before / 2 && replacement.Count(x => x < before / 2) >= Math.Ceiling(replacement.Length * .8)
            : Crosses(after) && replacement.Count(Crosses) >= Math.Ceiling(replacement.Length * .8);
    }

    private static int SelfTest()
    {
        ValidateMacVisibility(new() { ["document_visible"] = 1, ["slow_document_visible"] = 1 });
        foreach (var key in new[] { "document_visible", "slow_document_visible" })
        {
            foreach (var invalid in new[] { 0d, 2d, double.NaN, double.PositiveInfinity, double.NegativeInfinity })
            {
                var visibility = new Dictionary<string, double> { ["document_visible"] = 1, ["slow_document_visible"] = 1 };
                visibility[key] = invalid;
                var rejected = false;
                try { ValidateMacVisibility(visibility); }
                catch (InvalidOperationException) { rejected = true; }
                if (!rejected) throw new InvalidOperationException("Invalid macOS document visibility was accepted: " + key);
            }
            var missing = new Dictionary<string, double> { ["document_visible"] = 1, ["slow_document_visible"] = 1 };
            missing.Remove(key);
            var missingRejected = false;
            try { ValidateMacVisibility(missing); }
            catch (InvalidOperationException) { missingRejected = true; }
            if (!missingRejected) throw new InvalidOperationException("Missing macOS document visibility was accepted: " + key);
        }
        var missingDiagnosticRejected = false;
        try { ValidateTailDiagnostics(new()); }
        catch (InvalidOperationException) { missingDiagnosticRejected = true; }
        if (!missingDiagnosticRejected) throw new InvalidOperationException("A stale fixture without tail diagnostics was accepted.");
        ValidateTailDiagnostics(new() { ["diagnostic_binary_block16_count"] = 256, ["diagnostic_timer_probe_calls"] = 100000 });
        var allocations = new Dictionary<string, double>();
        foreach (var (name, count) in new[] { ("small_1k", 1500), ("large_256k", 100) })
        {
            allocations[name + "_operations"] = count;
            allocations[name + "_parent_allocated_bytes"] = count * 1234;
            allocations[name + "_parent_allocated_bytes_per_op"] = 1234;
        }
        foreach (var (name, chunks) in new[] { ("binary_192m", 4096), ("slow_binary_6m", 128) })
        {
            allocations[name + "_chunks"] = chunks;
            allocations[name + "_delivered_bytes"] = chunks * 48 * 1024;
            allocations[name + "_parent_allocated_bytes"] = chunks * 2345;
            allocations[name + "_parent_allocated_bytes_per_chunk"] = 2345;
            allocations[name + "_parent_allocated_bytes_per_mib"] = 2345 / (48.0 / 1024);
        }
        ValidateAllocations(allocations);
        allocations["binary_192m_parent_allocated_bytes_per_chunk"] *= 2;
        var denominatorRejected = false;
        try { ValidateAllocations(allocations); }
        catch (InvalidOperationException) { denominatorRejected = true; }
        if (!denominatorRejected) throw new InvalidOperationException("Wrong allocation denominator was accepted.");
        if (OwnedProfileCleanupFailure(null) is not IOException) throw new InvalidOperationException("Profile cleanup failure was not fatal.");
        var childFailure = new InvalidOperationException("Synthetic child failure.");
        if (OwnedProfileCleanupFailure(childFailure) is not AggregateException combined || combined.InnerExceptions.Count != 2 || !ReferenceEquals(combined.InnerExceptions[0], childFailure))
            throw new InvalidOperationException("Child failure was lost during profile cleanup failure.");
        if (Median([1,2,3,4]) != 2.5 || Median([1,2,3,4,5]) != 3) throw new InvalidOperationException("Median failed.");
        if (!Severe("binary_chunk_p99_ms", [1,1,1,1,1], [2,2,2,2,2])) throw new InvalidOperationException("Exact latency boundary was missed.");
        if (!Severe("binary_chunk_p99_ms", [1.000000001,1.000000001,1.000000001,1.000000001,1.000000001], [1.999999999,1.999999999,1.999999999,1.999999999,1.999999999]))
            throw new InvalidOperationException("Floating-point boundary below its representation was missed.");
        if (!Severe("binary_chunk_p99_ms", [.999999999,.999999999,.999999999,.999999999,.999999999], [2.000000001,2.000000001,2.000000001,2.000000001,2.000000001]))
            throw new InvalidOperationException("Floating-point boundary above its representation was missed.");
        if (Severe("binary_chunk_p99_ms", [1,1,1,1,1], [1.999,1.999,1.999,1.999,1.999])) throw new InvalidOperationException("A clearly sub-threshold latency was rounded into a regression.");
        if (!Severe("binary_chunk_p99_ms", [1,1,1,1,1], [1,2,2,2,2])) throw new InvalidOperationException("Four-of-five latency boundary was missed.");
        if (Severe("binary_chunk_p99_ms", [1,1,1,1,1], [1,1,2,2,2])) throw new InvalidOperationException("Three-of-five latency boundary was accepted.");
        if (Severe("small_p99_ms", [0.1,0.1,0.1,0.1,0.1], [.3,.3,.3,.3,.3])) throw new InvalidOperationException("Absolute floor failed.");
        if (Severe("startup_authorized_ipc_ms", [100,100,100,100,100], [100,100,100,100,10000])) throw new InvalidOperationException("Outlier exclusion failed.");
        if (!Severe("startup_authorized_ipc_ms", [100,100,100,100,100], [300,300,300,300,300])) throw new InvalidOperationException("Latency regression missed.");
        if (Severe("shutdown_after_result_ms", [2,2,2,2,2], [14,14,14,14,14])) throw new InvalidOperationException("Shutdown absolute floor failed.");
        if (!Severe("shutdown_after_result_ms", [15,15,15,15,15], [250,250,250,250,250])) throw new InvalidOperationException("Live-window shutdown regression missed.");
        if (Severe("shutdown_after_result_ms", [15,15,15,15,15], [15,15,250,250,250])) throw new InvalidOperationException("Shutdown repeatability threshold failed.");
        if (!Severe("binary_mib_per_sec", [100,100,100,100,100], [30,30,30,30,30])) throw new InvalidOperationException("Throughput regression missed.");
        if (Severe("startup_authorized_ipc_ms", [100,100,100,100,100], [100,100,300,300,300])) throw new InvalidOperationException("Repeatability threshold failed.");
        if (!Severe("startup_authorized_ipc_ms", [100,100,100,100,100], [100,300,300,300,300])) throw new InvalidOperationException("Repeatable latency regression missed.");
        if (Severe("parent_idle_cpu_pct_one_core", [.1,.1,.1,.1,.1], [1,1,1,1,1])) throw new InvalidOperationException("CPU absolute floor failed.");
        if (!Severe("parent_idle_cpu_pct_one_core", [1,1,1,1,1], [4,4,4,4,4])) throw new InvalidOperationException("CPU regression missed.");
        const double mib = 1024 * 1024;
        if (Severe("parent_idle_private_bytes", [10*mib,10*mib,10*mib,10*mib,10*mib], [30*mib,30*mib,30*mib,30*mib,30*mib])) throw new InvalidOperationException("Memory absolute floor failed.");
        if (!Severe("parent_idle_private_bytes", [10*mib,10*mib,10*mib,10*mib,10*mib], [50*mib,50*mib,50*mib,50*mib,50*mib])) throw new InvalidOperationException("Memory regression missed.");
        if (!Severe("parent_idle_physical_footprint_bytes", [10*mib,10*mib,10*mib,10*mib,10*mib], [50*mib,50*mib,50*mib,50*mib,50*mib])) throw new InvalidOperationException("Physical-footprint regression missed.");
        Console.WriteLine("PASS benchmark macOS visibility, allocation denominators, cleanup failure, median, numerical boundaries, repeatability, live-window shutdown and regression-floor checks.");
        return 0;
    }
}

[JsonSerializable(typeof(Dictionary<string, double>))]
internal partial class RunnerJson : JsonSerializerContext;
