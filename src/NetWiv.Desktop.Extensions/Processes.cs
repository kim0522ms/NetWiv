using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace NetWiv.Desktop.Extensions;

/// <summary>A trusted host's fixed executable/cwd/environment and mandatory argument policy. Permitting an interpreter can grant arbitrary execution.</summary>
public sealed class AllowedProcess
{
    internal string Executable { get; }
    internal string WorkingDirectory { get; }
    internal IReadOnlyDictionary<string, string> Environment { get; }
    internal Func<IReadOnlyList<string>, bool> AcceptArguments { get; }
    public AllowedProcess(string executable, string workingDirectory, Func<IReadOnlyList<string>, bool> acceptArguments,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        if (!Path.IsPathFullyQualified(executable) || !Path.IsPathFullyQualified(workingDirectory))
            throw new ArgumentException("Executable and working directory must be fixed absolute paths.");
        ArgumentNullException.ThrowIfNull(acceptArguments);
        (Executable, WorkingDirectory, AcceptArguments) = (Path.GetFullPath(executable), Path.GetFullPath(workingDirectory), acceptArguments);
        Environment = environment is null ? new Dictionary<string, string>() : new Dictionary<string, string>(environment);
    }

    public static AllowedProcess Sidecar(ScopedFileSystem resources, string path, string workingDirectory,
        Func<IReadOnlyList<string>, bool> acceptArguments, IReadOnlyDictionary<string, string>? environment = null) =>
        new(resources.Resolve(path, FilePermissions.Read), workingDirectory, acceptArguments, environment);
}

public enum ProcessOutputKind { StandardOutput, StandardError }
public sealed record ProcessOutput(ProcessOutputKind Kind, byte[] Data);
public sealed record ProcessResult(int ExitCode, byte[] StandardOutput, byte[] StandardError);

/// <summary>Aliases resolve only to host-created definitions. Leases own and terminate only processes they started.</summary>
public sealed class ProcessService : IAsyncDisposable
{
    private readonly IReadOnlyDictionary<string, AllowedProcess> allowed;
    private readonly object gate = new();
    private readonly HashSet<ProcessLease> processes = [];
    private bool disposed;
    private Task? disposal;
    public ProcessService(IReadOnlyDictionary<string, AllowedProcess> allowed)
    {
        ArgumentNullException.ThrowIfNull(allowed);
        this.allowed = new Dictionary<string, AllowedProcess>(allowed, StringComparer.Ordinal);
    }

    public ProcessLease Start(string alias, IReadOnlyList<string> arguments, int outputCapacity = 32,
        int maximumOutputBytes = 16 * 1024 * 1024, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        if (outputCapacity <= 0 || maximumOutputBytes <= 0) throw new ArgumentOutOfRangeException(nameof(outputCapacity));
        var snapshot = arguments.ToArray();
        if (snapshot.Length > 1024 || snapshot.Any(argument => argument is null || argument.Contains('\0') || argument.Length > 32768))
            throw new ArgumentException("The argument list is invalid or too large.", nameof(arguments));
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!allowed.TryGetValue(alias, out var definition) || !definition.AcceptArguments(Array.AsReadOnly(snapshot)))
                throw new UnauthorizedAccessException("The executable or arguments are not allowed by the host.");
            cancellation.ThrowIfCancellationRequested();
            var start = new ProcessStartInfo(definition.Executable)
            {
                WorkingDirectory = definition.WorkingDirectory, UseShellExecute = false,
                RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
                CreateNoWindow = true
            };
            start.Environment.Clear();
            foreach (var pair in definition.Environment) start.Environment.Add(pair.Key, pair.Value);
            foreach (var argument in snapshot) start.ArgumentList.Add(argument);
            var process = new Process { StartInfo = start };
            try
            {
                if (!process.Start()) throw new IOException("The process did not start.");
                var lease = new ProcessLease(process, outputCapacity, maximumOutputBytes, Remove, cancellation);
                processes.Add(lease);
                return lease;
            }
            catch { process.Dispose(); throw; }
        }
    }

    public async Task<ProcessResult> RunAsync(string alias, IReadOnlyList<string> arguments,
        int maximumOutputBytes = 16 * 1024 * 1024, CancellationToken cancellation = default)
    {
        await using var lease = Start(alias, arguments, maximumOutputBytes: maximumOutputBytes, cancellation: cancellation);
        lease.CloseInput();
        using var stdout = new MemoryStream();
        using var stderr = new MemoryStream();
        await foreach (var output in lease.ReadOutputAsync(cancellation).ConfigureAwait(false))
            await (output.Kind == ProcessOutputKind.StandardOutput ? stdout : stderr).WriteAsync(output.Data, cancellation).ConfigureAwait(false);
        return new(await lease.Completion.ConfigureAwait(false), stdout.ToArray(), stderr.ToArray());
    }

    private void Remove(ProcessLease lease) { lock (gate) processes.Remove(lease); }
    public ValueTask DisposeAsync()
    {
        ProcessLease[] snapshot;
        TaskCompletionSource completion;
        lock (gate)
        {
            if (disposal is not null) return new(disposal);
            disposed = true;
            snapshot = processes.ToArray();
            processes.Clear();
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            disposal = completion.Task;
        }
        _ = DisposeCoreAsync(snapshot, completion);
        return new(completion.Task);
    }
    private static async Task DisposeCoreAsync(ProcessLease[] snapshot, TaskCompletionSource completion)
    {
        List<Exception>? errors = null;
        foreach (var process in snapshot)
        {
            try { await process.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { (errors ??= []).Add(error); }
        }
        if (errors is not null) completion.TrySetException(new AggregateException(errors));
        else completion.TrySetResult();
    }
}

public sealed class ProcessLease : IAsyncDisposable
{
    private readonly Process process;
    private readonly Channel<ProcessOutput> output;
    private readonly CancellationTokenSource lifetime;
    private readonly CancellationTokenRegistration cancellation;
    private readonly Action<ProcessLease> removed;
    private readonly int maximumOutputBytes;
    private long outputBytes;
    private readonly object disposalGate = new();
    private Task? disposal;
    private int reading;
    internal ProcessLease(Process process, int capacity, int maximumOutputBytes, Action<ProcessLease> removed, CancellationToken token)
    {
        this.process = process;
        this.maximumOutputBytes = maximumOutputBytes;
        this.removed = removed;
        output = Channel.CreateBounded<ProcessOutput>(new BoundedChannelOptions(capacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        cancellation = lifetime.Token.Register(Kill);
        Completion = ObserveAsync();
    }
    /// <summary>Completes after exit and output delivery; consume output concurrently to provide backpressure credit.</summary>
    public Task<int> Completion { get; }

    public async Task WriteInputAsync(ReadOnlyMemory<byte> data, CancellationToken cancellation = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellation);
        await process.StandardInput.BaseStream.WriteAsync(data, linked.Token).ConfigureAwait(false);
        await process.StandardInput.BaseStream.FlushAsync(linked.Token).ConfigureAwait(false);
    }
    public void CloseInput() => process.StandardInput.Close();
    public void Terminate() => lifetime.Cancel();

    public async IAsyncEnumerable<ProcessOutput> ReadOutputAsync([EnumeratorCancellation] CancellationToken cancellation = default)
    {
        if (Interlocked.Exchange(ref reading, 1) != 0) throw new InvalidOperationException("A process output stream has one reader.");
        try
        {
            await foreach (var item in output.Reader.ReadAllAsync(cancellation).ConfigureAwait(false)) yield return item;
            // The reader can resume from TryComplete before ObserveAsync returns.
            // Do not treat normal EOF as an abandoned stream and cancel the lease.
            await Completion.ConfigureAwait(false);
        }
        finally { if (!Completion.IsCompleted) await DisposeAsync().ConfigureAwait(false); }
    }

    private async Task<int> ObserveAsync()
    {
        try
        {
            await Task.WhenAll(PumpAsync(process.StandardOutput.BaseStream, ProcessOutputKind.StandardOutput),
                PumpAsync(process.StandardError.BaseStream, ProcessOutputKind.StandardError), process.WaitForExitAsync(lifetime.Token)).ConfigureAwait(false);
            var exitCode = process.ExitCode;
            output.Writer.TryComplete();
            return exitCode;
        }
        catch (Exception error)
        {
            Kill();
            output.Writer.TryComplete(error);
            throw;
        }
    }
    private async Task PumpAsync(Stream stream, ProcessOutputKind kind)
    {
        try
        {
            var buffer = new byte[4096];
            while (true)
            {
                var count = await stream.ReadAsync(buffer, lifetime.Token).ConfigureAwait(false);
                if (count == 0) return;
                if (Interlocked.Add(ref outputBytes, count) > maximumOutputBytes) throw new IOException("The process output limit was exceeded.");
                await output.Writer.WriteAsync(new(kind, buffer.AsSpan(0, count).ToArray()), lifetime.Token).ConfigureAwait(false);
            }
        }
        catch { lifetime.Cancel(); throw; }
    }
    private void Kill()
    {
        try { if (!process.HasExited) process.Kill(true); }
        catch (InvalidOperationException) { }
    }
    public ValueTask DisposeAsync()
    {
        lock (disposalGate) return new(disposal ??= DisposeCoreAsync());
    }
    private async Task DisposeCoreAsync()
    {
        try
        {
            lifetime.Cancel();
            try { await Completion.ConfigureAwait(false); } catch { /* Output/completion conveys the operation failure. */ }
            await process.WaitForExitAsync().ConfigureAwait(false);
        }
        finally
        {
            cancellation.Dispose();
            lifetime.Dispose();
            process.Dispose();
            removed(this);
        }
    }
}
