using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using NetWiv.Desktop;
using NetWiv.Desktop.Integration;
using NetWiv.Desktop.MacOS;

internal static partial class MacRestartSmoke
{
    private static string[] Arguments() => ["", "space value", "quote\"value", "literal $(no-shell);&", "한글-λ", "trailing\\"];
    private static string Pipe(string nonce, bool replacement) => "nwr" + Convert.ToBase64String(Convert.FromHexString(nonce)).TrimEnd('=').Replace('+', '-').Replace('/', '_') + (replacement ? "r" : "o");
    private static DesktopAppIdentity Identity(string nonce, string state, int oldPid) => new(
        "org.netwiv.restart.x" + nonce, "Owned AppKit restart fixture", Environment.ProcessPath!,
        ["--restart-child", nonce, state, oldPid.ToString(CultureInfo.InvariantCulture)]);

    internal static int Run(string[] arguments)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("Run the owned restart fixture on macOS.");
        if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet")
            throw new InvalidOperationException("Restart acceptance requires the published apphost.");
        if (arguments[0] != "--restart") { RunChild(arguments); return 0; }
        var nonce = Guid.NewGuid().ToString("N");
        var state = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "netwiv-owned-restart-" + nonce));
        Directory.CreateDirectory(state, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var oldPipe = Server(nonce, false);
        using var nextPipe = Server(nonce, true);
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
        foreach (var value in new[] { "--restart-host", nonce, state }) start.ArgumentList.Add(value);
        using var old = Process.Start(start) ?? throw new InvalidOperationException("Owned restart host did not launch.");
        Process? next = null;
        try
        {
            AssertExecutable(old);
            oldPipe.WaitForConnectionAsync(deadline.Token).GetAwaiter().GetResult();
            using var oldReader = new BinaryReader(oldPipe, Encoding.UTF8, true);
            using var oldWriter = new BinaryWriter(oldPipe, Encoding.UTF8, true);
            var identity = Identity(nonce, state, old.Id);
            Proof(oldReader, "old-native-stopped", nonce, old.Id, identity.Owner, deadline.Token);
            nextPipe.WaitForConnectionAsync(deadline.Token).GetAwaiter().GetResult();
            using var nextReader = new BinaryReader(nextPipe, Encoding.UTF8, true);
            using var nextWriter = new BinaryWriter(nextPipe, Encoding.UTF8, true);
            Require(Read(nextReader.ReadString, deadline.Token) == "replacement-started" && Read(nextReader.ReadString, deadline.Token) == nonce);
            var nextPid = Read(nextReader.ReadInt32, deadline.Token);
            Require(nextPid != old.Id && nextPid != Environment.ProcessId);
            next = Process.GetProcessById(nextPid);
            AssertExecutable(next);
            using var exit = new ExitStatus(nextPid);
            nextWriter.Write(nonce); nextWriter.Flush();
            Proof(nextReader, "replacement-primary", nonce, nextPid, identity.Owner, deadline.Token);
            Require(!old.HasExited); // Primary was released by lifecycle teardown, not process death.
            Proof(nextReader, "replacement-native-stopped", nonce, nextPid, identity.Owner, deadline.Token);
            nextWriter.Write(nonce + ":exit"); nextWriter.Flush();
            exit.RequireZero();
            oldWriter.Write(nonce + ":exit"); oldWriter.Flush();
            old.WaitForExitAsync(deadline.Token).GetAwaiter().GetResult();
            Require(old.ExitCode == 0);
            Console.WriteLine("PASS: published AppKit restart, literal arguments, WK IPC, primary reacquisition while old process lives and exact-child exit zero");
            return 0;
        }
        finally
        {
            try { StopOwned(next); }
            finally { StopOwned(old); next?.Dispose(); Directory.Delete(state, true); }
        }
    }

    private static NamedPipeServerStream Server(string nonce, bool replacement) => new(Pipe(nonce, replacement),
        PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    private static void RunChild(string[] args)
    {
        var restarting = args[0] == "--restart-host";
        Require(restarting ? args.Length == 3 : args.Length == 4 + Arguments().Length);
        var nonce = args[1]; var state = args[2];
        Require(Guid.TryParseExact(nonce, "N", out _));
        var oldPid = restarting ? Environment.ProcessId : int.Parse(args[3], CultureInfo.InvariantCulture);
        if (!restarting) Require(args[4..].SequenceEqual(Arguments()));
        using var watchdog = new Timer(_ => Environment.Exit(124), null, TimeSpan.FromSeconds(45), Timeout.InfiniteTimeSpan);
        using var pipe = new NamedPipeClientStream(".", Pipe(nonce, !restarting), PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        pipe.Connect(15000);
        using var reader = new BinaryReader(pipe, Encoding.UTF8, true);
        using var writer = new BinaryWriter(pipe, Encoding.UTF8, true);
        if (!restarting)
        {
            writer.Write("replacement-started"); writer.Write(nonce); writer.Write(Environment.ProcessId); writer.Flush();
            Require(reader.ReadString() == nonce);
        }
        var identity = Identity(nonce, state, oldPid);
        var admission = SingleInstanceSession.StartOrForwardAsync(identity, new LaunchActivation([], state), state).GetAwaiter().GetResult();
        Require(!admission.Forwarded && admission.Primary is not null);
        if (!restarting) Write(writer, "replacement-primary", nonce, identity.Owner);
        var activation = new SingleInstanceActivation(admission.Primary!, new AppIntegrationDeclaration());
        var lifecycle = new Lifecycle();
        var backend = new MacOSDesktopBackend();
        var handler = new DesktopRestartHandler(identity);
        var mutable = Arguments();
        var plan = handler.CreatePlan(mutable); mutable[1] = "mutated";
        Require(plan.Arguments.SequenceEqual(Arguments()));
        try { handler.Restart(new DesktopRestartPlan(identity.ExecutablePath + ".not-owned", [])); throw new InvalidOperationException("Unowned restart accepted."); }
        catch (ArgumentException) { }
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DesktopSession? running = null;
        MacOSWindowHost? native = null;
        Task? startup = null;
        var builder = DesktopApplication.CreateBuilder(backend);
        builder.Lifecycles.Add(activation); builder.Lifecycles.Add(lifecycle);
        builder.Endpoints.Add("restart-ready", SmokeJson.Default.String, SmokeJson.Default.String, (value, context, _) =>
        {
            Require(context.WindowId == "restart" && context.Origin.Scheme == "netwiv" && context.Origin.Host == "app");
            if (value == nonce + ":confirmed") ready.TrySetResult(); else Require(value == nonce);
            return ValueTask.FromResult(value);
        });
        builder.Permissions.AllowLocal("restart-ready");
        var restarter = new Restarter(handler, () => { AssertStopped(); Write(writer, "old-native-stopped", nonce, identity.Owner); });
        if (restarting) builder.RestartHandler = restarter;
        try
        {
            using var app = builder.Build();
            async Task Start(DesktopSession session)
            {
                running = session;
                try
                {
                    Require(session.CanRestart == restarting);
                    var window = await session.CreateWindowAsync(new WindowOptions { Id = "restart", Visible = false, InitiallyFocused = false }, Page(nonce));
                    native = (MacOSWindowHost)window.Host;
                    await ready.Task.WaitAsync(TimeSpan.FromSeconds(15));
                    await window.SetTitleAsync("Owned AppKit restart ready");
                    if (restarting) await session.RequestRestartAsync(plan); else await session.StopAsync();
                }
                finally { await session.StopAsync(); }
            }
            app.Run(session => { startup = Start(session); return new ValueTask(startup); });
            startup!.GetAwaiter().GetResult();
            AssertStopped();
            if (restarting)
            {
                Require(restarter.Calls == 1);
            }
            else Write(writer, "replacement-native-stopped", nonce, identity.Owner);
            Require(reader.ReadString() == nonce + ":exit");
        }
        finally { activation.DisposeAsync().AsTask().GetAwaiter().GetResult(); }

        void AssertStopped()
        {
            Require(running?.State == DesktopSessionState.Stopped && running.Windows.Count == 0 && lifecycle.Stopped
                && native is { HasCallbackRoot: false, PendingResourceCount: 0, Handle: 0 });
            try { running!.Dispatcher.Post(() => throw new InvalidOperationException("Stopped work executed.")); }
            catch (InvalidOperationException) { return; }
            throw new InvalidOperationException("Stopped dispatcher accepted restart work.");
        }
    }

    private static WebViewOptions Page(string nonce) => new()
    {
        Context = new BrowserContextOptions { Ephemeral = true },
        ResourceHandler = (_, _) => ValueTask.FromResult(new ResourceResponse(200, "text/html", Encoding.UTF8.GetBytes("""
            <!doctype html><script>(async()=>{
            while(!this.__NETWIV_DESKTOP__)await new Promise(r=>setTimeout(r,5));
            const b=this.__NETWIV_DESKTOP__,p=new Map();let next=0;
            b.subscribe(m=>{const r=p.get(m.id);if(r){p.delete(m.id);r(m);}});
            const call=a=>new Promise(r=>{const id=String(++next);p.set(id,r);b.postMessage(JSON.stringify({version:1,type:'invoke',id,endpoint:'restart-ready',args:a}));});
            const n='NONCE';const m=await call(n);if(!m.ok||m.value!==n)throw Error('restart echo');await call(n+':confirmed');
            })();</script>
            """.Replace("NONCE", nonce, StringComparison.Ordinal))))
    };

    private static T Read<T>(Func<T> read, CancellationToken token) => Task.Run(read, token).WaitAsync(token).GetAwaiter().GetResult();
    private static void Proof(BinaryReader reader, string stage, string nonce, int pid, string owner, CancellationToken token) =>
        Require(Read(reader.ReadString, token) == stage && Read(reader.ReadString, token) == nonce && Read(reader.ReadInt32, token) == pid && Read(reader.ReadString, token) == owner);
    private static void Write(BinaryWriter writer, string stage, string nonce, string owner)
    { writer.Write(stage); writer.Write(nonce); writer.Write(Environment.ProcessId); writer.Write(owner); writer.Flush(); }
    private static void Require(bool condition) { if (!condition) throw new InvalidOperationException("Owned AppKit restart assertion failed."); }
    private static unsafe void AssertExecutable(Process process)
    {
        Span<byte> path = stackalloc byte[4096];
        fixed (byte* buffer = path)
        {
            var length = ProcessPath(process.Id, buffer, (uint)path.Length);
            Require(length > 0 && length < path.Length);
            Require(Path.GetFullPath(Encoding.UTF8.GetString(path[..length])) == Path.GetFullPath(Environment.ProcessPath!));
        }
    }
    private static void StopOwned(Process? process)
    {
        if (process is null || process.HasExited) return;
        try { AssertExecutable(process); process.Kill(); }
        catch (InvalidOperationException) when (process.HasExited) { }
        process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
    }
    [LibraryImport("libproc", EntryPoint = "proc_pidpath", SetLastError = true)]
    private static unsafe partial int ProcessPath(int pid, byte* buffer, uint size);
    // The runtime owns SIGCHLD/reaping. Darwin's public NOTE_EXITSTATUS observes
    // the exact same-user process independently, without adopting or scanning it.
    private sealed unsafe class ExitStatus : IDisposable
    {
        private int queue;
        private readonly int pid;
        internal ExitStatus(int processId)
        {
            pid = processId;
            Require(sizeof(KEvent) == 48);
            queue = KQueue();
            Require(queue >= 0);
            var change = new KEvent { Ident = (ulong)pid, Filter = -5, Flags = 0x0011, FilterFlags = 0x84000000 };
            if (KEvent64(queue, &change, 1, null, 0, 0, null) != 0)
            { Dispose(); throw new InvalidOperationException("Could not observe the exact owned replacement exit."); }
        }
        internal void RequireZero()
        {
            KEvent result = default;
            var timeout = new Timespec { Seconds = 10 };
            Require(KEvent64(queue, null, 0, &result, 1, 0, &timeout) == 1 && result.Ident == (ulong)pid
                && result.Filter == -5 && (result.Flags & 0x4000) == 0 && (result.FilterFlags & 0x80000000) != 0 && result.Data == 0);
        }
        public void Dispose() { if (queue >= 0) { Close(queue); queue = -1; } }
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct KEvent
    {
        internal ulong Ident;
        internal short Filter;
        internal ushort Flags;
        internal uint FilterFlags;
        internal long Data;
        internal ulong UserData, Extra0, Extra1;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Timespec { internal long Seconds, Nanoseconds; }
    [LibraryImport("libSystem.B.dylib", EntryPoint = "kqueue", SetLastError = true)]
    private static partial int KQueue();
    [LibraryImport("libSystem.B.dylib", EntryPoint = "kevent64", SetLastError = true)]
    private static unsafe partial int KEvent64(int queue, KEvent* changes, int changeCount, KEvent* events, int eventCount, uint flags, Timespec* timeout);
    [LibraryImport("libSystem.B.dylib", EntryPoint = "close")]
    private static partial int Close(int descriptor);
    private sealed class Restarter(DesktopRestartHandler handler, Action beforeLaunch) : IDesktopRestartHandler
    {
        internal int Calls;
        public void Restart(DesktopRestartPlan plan) { Require(++Calls == 1); beforeLaunch(); handler.Restart(plan); }
    }
    private sealed class Lifecycle : IDesktopLifecycle
    {
        internal bool Stopped;
        public ValueTask StartAsync(DesktopSession session, CancellationToken token) => ValueTask.CompletedTask;
        public ValueTask StopAsync(DesktopSession session, CancellationToken token) { Stopped = true; return ValueTask.CompletedTask; }
    }
}
