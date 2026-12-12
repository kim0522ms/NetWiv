using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using NetWiv.Desktop;
using NetWiv.Desktop.Integration;
using NetWiv.Desktop.Linux;

internal static partial class RestartChecks
{
    private static string[] RestartArguments() => ["", "space value", "quote\"value", "literal $(no-shell);&", "한글-λ", "trailing\\"];

    private static DesktopAppIdentity RestartIdentity(string pipe, string nonce, string state, int oldProcess)
        => new("org.netwiv.restart.x" + nonce, "Owned native restart fixture", Environment.ProcessPath!,
            ["--restart-child", pipe, nonce, state, oldProcess.ToString(CultureInfo.InvariantCulture)]);

    internal static void Run()
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Run the owned restart fixture on Linux.");
        if (GetSubreaper(37, out var previous, 0, 0, 0) != 0 || SetSubreaper(36, 1, 0, 0, 0) != 0)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        try { CheckRestart(); }
        finally
        {
            if (SetSubreaper(36, checked((nuint)previous), 0, 0, 0) != 0)
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        }
        Console.WriteLine("PASS: published executable native restart, literal arguments and primary reacquisition before old process exit");
    }
    private static void CheckRestart()
    {
        if (string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "dotnet", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Restart acceptance requires the published application executable.");
        string nonce = Guid.NewGuid().ToString("N"), pipe = "netwiv-restart-" + nonce;
        string state = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "netwiv-owned-restart-" + nonce));
        if (OperatingSystem.IsLinux()) Directory.CreateDirectory(state, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var server = new NamedPipeServerStream(pipe, PipeDirection.InOut, 2, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        foreach (string argument in new[] { "--restart-host", pipe, nonce, state }) start.ArgumentList.Add(argument);
        using Process old = Process.Start(start) ?? throw new InvalidOperationException("The owned restart host did not launch.");
        Process? replacement = null;
        try
        {
            AssertRestartExecutable(old);
            server.WaitForConnectionAsync(deadline.Token).GetAwaiter().GetResult();
            using var reader = new BinaryReader(server, Encoding.UTF8, leaveOpen: true);
            DesktopAppIdentity identity = RestartIdentity(pipe, nonce, state, old.Id);
            ReadRestartProof(reader, "old-native-stopped", nonce, old.Id, identity.Owner, deadline.Token);
            using var replacementServer = new NamedPipeServerStream(pipe, PipeDirection.InOut, 2, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            replacementServer.WaitForConnectionAsync(deadline.Token).GetAwaiter().GetResult();
            using var replacementReader = new BinaryReader(replacementServer, Encoding.UTF8, leaveOpen: true);
            if (ReadRestartString(replacementReader, deadline.Token) != "replacement-started" || ReadRestartString(replacementReader, deadline.Token) != nonce)
                throw new InvalidOperationException("Unexpected restart replacement identity.");
            int replacementId = ReadRestartInt(replacementReader, deadline.Token);
            if (replacementId == old.Id || replacementId == Environment.ProcessId)
                throw new InvalidOperationException("Restart did not create a distinct owned process.");
            replacement = Process.GetProcessById(replacementId);
            AssertRestartExecutable(replacement);
            using (var proceed = new BinaryWriter(replacementServer, Encoding.UTF8, leaveOpen: true))
            { proceed.Write(nonce); proceed.Flush(); }
            ReadRestartProof(replacementReader, "replacement-primary", nonce, replacement.Id, identity.Owner, deadline.Token);
            if (old.HasExited) throw new InvalidOperationException("Primary ownership was not proven released before old process exit.");
            using (var acknowledge = new BinaryWriter(server, Encoding.UTF8, leaveOpen: true))
            { acknowledge.Write(nonce + ":finish"); acknowledge.Flush(); }
            old.WaitForExitAsync(deadline.Token).GetAwaiter().GetResult();
            if (old.ExitCode != 0) throw new InvalidOperationException("The old native restart host failed.");
            ReadRestartProof(replacementReader, "replacement-native-stopped", nonce, replacement.Id, identity.Owner, deadline.Token);
            WaitForAdoption(replacementId, deadline.Token);
            using (var exit = new BinaryWriter(replacementServer, Encoding.UTF8, leaveOpen: true))
            { exit.Write(nonce + ":exit"); exit.Flush(); }
            var status = ReapReplacement(replacementId, deadline.Token);
            if (status != 0) throw new InvalidOperationException("The replacement did not exit normally with status zero.");
        }
        finally
        {
            try { StopOwnedRestartProcess(old); }
            finally
            {
                try { if (replacement is not null) CleanupReplacement(replacement); }
                finally { replacement?.Dispose(); Directory.Delete(state, recursive: true); }
            }
        }
    }

    private static void AssertRestartExecutable(Process process)
    {
        var executable = new FileInfo("/proc/" + process.Id.ToString(CultureInfo.InvariantCulture) + "/exe").ResolveLinkTarget(returnFinalTarget: true)?.FullName;
        if (executable is null || !string.Equals(Path.GetFullPath(executable), Path.GetFullPath(Environment.ProcessPath!), StringComparison.Ordinal))
            throw new InvalidOperationException("Restart launched an executable outside the owned application identity.");
    }
    private static void StopOwnedRestartProcess(Process? process)
    {
        if (process is null || process.HasExited) return;
        try
        {
            AssertRestartExecutable(process);
            process.Kill(); // Only this fixture's exact Process object, never a process-tree/name sweep.
        }
        catch (InvalidOperationException) when (process.HasExited) { }
        process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
    }

    private static void ReadRestartProof(BinaryReader reader, string stage, string nonce, int process, string owner, CancellationToken deadline)
    {
        if (ReadRestartString(reader, deadline) != stage || ReadRestartString(reader, deadline) != nonce
            || ReadRestartInt(reader, deadline) != process || ReadRestartString(reader, deadline) != owner)
            throw new InvalidOperationException("The owned native restart proof did not match its launch.");
    }

    private static string ReadRestartString(BinaryReader reader, CancellationToken deadline)
        => Task.Run(reader.ReadString, deadline).WaitAsync(deadline).GetAwaiter().GetResult();
    private static int ReadRestartInt(BinaryReader reader, CancellationToken deadline)
        => Task.Run(reader.ReadInt32, deadline).WaitAsync(deadline).GetAwaiter().GetResult();

    private static void WriteRestartProof(BinaryWriter writer, string stage, string nonce, string owner)
    {
        writer.Write(stage); writer.Write(nonce); writer.Write(Environment.ProcessId); writer.Write(owner); writer.Flush();
    }

    internal static void RunProcess(string[] arguments)
    {
        bool restarting = arguments[0] == "--restart-host";
        if (restarting ? arguments.Length != 4 : arguments.Length != 5 + RestartArguments().Length)
            throw new InvalidOperationException("Unexpected owned restart argument count.");
        string pipe = arguments[1], nonce = arguments[2], state = arguments[3];
        if (nonce.Length != 32 || !Guid.TryParseExact(nonce, "N", out _) || pipe != "netwiv-restart-" + nonce)
            throw new InvalidOperationException("Invalid owned restart nonce.");
        int oldProcess = restarting ? Environment.ProcessId : int.Parse(arguments[4], CultureInfo.InvariantCulture);
        if (!restarting && !arguments[5..].SequenceEqual(RestartArguments()))
            throw new InvalidOperationException("Restart changed literal empty, quoted, Unicode or trailing-slash arguments.");
        // A broken launch cannot recurse indefinitely or outlive this owned test.
        using var watchdog = new Timer(_ => Environment.Exit(124), null, TimeSpan.FromSeconds(45), Timeout.InfiniteTimeSpan);
        using var client = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        client.Connect(15000);
        using var writer = new BinaryWriter(client, Encoding.UTF8, leaveOpen: true);
        if (!restarting)
        {
            writer.Write("replacement-started"); writer.Write(nonce); writer.Write(Environment.ProcessId); writer.Flush();
            using var proceed = new BinaryReader(client, Encoding.UTF8, leaveOpen: true);
            if (proceed.ReadString() != nonce) throw new InvalidOperationException("Unexpected replacement execution acknowledgement.");
        }
        DesktopAppIdentity identity = RestartIdentity(pipe, nonce, state, oldProcess);
        InstanceAdmission admission = SingleInstanceSession.StartOrForwardAsync(identity, new LaunchActivation([], state), state).GetAwaiter().GetResult();
        if (admission.Forwarded || admission.Primary is null)
            throw new InvalidOperationException("The replacement forwarded to the old instance instead of acquiring primary ownership.");
        if (!restarting) WriteRestartProof(writer, "replacement-primary", nonce, identity.Owner);
        var activation = new SingleInstanceActivation(admission.Primary, new AppIntegrationDeclaration());
        var lifecycle = new RestartLifecycle();
        var backend = new LinuxDesktopBackend();
        var handler = new DesktopRestartHandler(identity);
        string[] mutable = RestartArguments();
        DesktopRestartPlan plan = handler.CreatePlan(mutable);
        mutable[1] = "mutated after plan";
        if (!plan.Arguments.SequenceEqual(RestartArguments())) throw new InvalidOperationException("Restart plan retained mutable arguments.");
        try { handler.Restart(new DesktopRestartPlan(identity.ExecutablePath + ".not-owned", [])); throw new InvalidOperationException("Restart accepted an unowned executable."); }
        catch (ArgumentException) { }
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DesktopSession? running = null;
        LinuxWindow? native = null;
        nint handle = 0;
        Task? startupWork = null;
        var builder = DesktopApplication.CreateBuilder(backend);
        builder.Lifecycles.Add(activation);
        builder.Lifecycles.Add(lifecycle);
        builder.Endpoints.Add("restart-ready", SmokeJson.Default.String, SmokeJson.Default.String, (value, context, _) =>
        {
            if (context.WindowId != "restart" || context.Origin.Scheme != "netwiv" || context.Origin.Host != "app") throw new InvalidOperationException("Restart readiness lost its local document identity.");
            if (value == nonce + ":confirmed") ready.TrySetResult();
            else if (value != nonce) throw new InvalidOperationException("Unexpected restart readiness nonce.");
            return ValueTask.FromResult(value);
        });
        builder.Permissions.AllowLocal("restart-ready");
        var restarter = new CheckedRestarter(handler, () =>
        {
            (startupWork ?? throw new InvalidOperationException("The restart startup did not run.")).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            AssertRestartNativeStopped(backend, running!, native!, handle, lifecycle);
            WriteRestartProof(writer, "old-native-stopped", nonce, identity.Owner);
        });
        if (restarting) builder.RestartHandler = restarter;
        try
        {
            using DesktopApplication app = builder.Build();
            async Task StartupAsync(DesktopSession session)
            {
                running = session;
                try
                {
                    if (session.CanRestart != restarting) throw new InvalidOperationException("The replacement inherited a restart loop.");
                    DesktopWindow window = await session.CreateWindowAsync(new WindowOptions { Id = "restart", Visible = false }, RestartPage(nonce));
                    native = (LinuxWindow)window.Host;
                    handle = ((INativeWindowHandle)window.Host).Handle;
                    await ready.Task.WaitAsync(TimeSpan.FromSeconds(15));
                    await window.SetTitleAsync("Owned native restart ready");
                    if (restarting) await session.RequestRestartAsync(plan);
                    else await session.StopAsync();
                }
                finally { await session.StopAsync(); }
            }
            app.Run(session => { startupWork = StartupAsync(session); return new ValueTask(startupWork); });
            (startupWork ?? throw new InvalidOperationException("The restart startup did not run.")).GetAwaiter().GetResult();
            AssertRestartNativeStopped(backend, running!, native!, handle, lifecycle);
            if (restarting && restarter.Calls != 1) throw new InvalidOperationException("Restart did not launch exactly once.");
            if (restarting)
            {
                using var acknowledge = new BinaryReader(client, Encoding.UTF8, leaveOpen: true);
                if (acknowledge.ReadString() != nonce + ":finish") throw new InvalidOperationException("Unexpected replacement ownership acknowledgement.");
            }
            else
            {
                WriteRestartProof(writer, "replacement-native-stopped", nonce, identity.Owner);
                using var exit = new BinaryReader(client, Encoding.UTF8, leaveOpen: true);
                if (exit.ReadString() != nonce + ":exit") throw new InvalidOperationException("Unexpected replacement exit acknowledgement.");
            }
        }
        finally { activation.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }

    private static void WaitForAdoption(int processId, CancellationToken deadline)
    {
        while (true)
        {
            deadline.ThrowIfCancellationRequested();
            var result = waitpid(processId, out _, 1);
            if (result == 0) return; // The exact, still-running process is now our child.
            if (result == processId) throw new InvalidOperationException("The replacement exited before its exit acknowledgement.");
            var error = Marshal.GetLastPInvokeError();
            if (error is not (4 or 10)) throw new System.ComponentModel.Win32Exception(error);
            Task.Delay(10, deadline).GetAwaiter().GetResult();
        }
    }
    private static int ReapReplacement(int processId, CancellationToken deadline)
    {
        while (true)
        {
            deadline.ThrowIfCancellationRequested();
            var result = waitpid(processId, out var status, 1);
            if (result == processId) return status;
            if (result < 0 && Marshal.GetLastPInvokeError() != 4) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
            Task.Delay(10, deadline).GetAwaiter().GetResult();
        }
    }
    private static void CleanupReplacement(Process replacement)
    {
        var result = waitpid(replacement.Id, out _, 1);
        if (result == replacement.Id || result < 0 && Marshal.GetLastPInvokeError() == 10) return;
        if (result < 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        try { AssertRestartExecutable(replacement); }
        catch (InvalidOperationException)
        {
            if (waitpid(replacement.Id, out _, 1) == replacement.Id) return;
            throw;
        }
        replacement.Kill();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        ReapReplacement(replacement.Id, timeout.Token);
    }

    [LibraryImport("libc.so.6", EntryPoint = "prctl", SetLastError = true)]
    private static partial int GetSubreaper(int option, out int value, nuint arg3, nuint arg4, nuint arg5);
    [LibraryImport("libc.so.6", EntryPoint = "prctl", SetLastError = true)]
    private static partial int SetSubreaper(int option, nuint value, nuint arg3, nuint arg4, nuint arg5);
    [LibraryImport("libc.so.6", SetLastError = true)]
    private static partial int waitpid(int processId, out int status, int options);

    private static void AssertRestartNativeStopped(LinuxDesktopBackend backend, DesktopSession session, LinuxWindow native, nint handle, RestartLifecycle lifecycle)
    {
        if (session.State != DesktopSessionState.Stopped || !backend.IsNativeStateReleased || LinuxWindow.CallbackRootCount != 0
            || native.Handle != 0 || CreationChecks.NativeWindowExists(handle) || !lifecycle.Stopped)
            throw new InvalidOperationException("Restart ran before deterministic native/lifecycle teardown.");
        try { session.Dispatcher.Post(() => throw new InvalidOperationException("Stopped dispatcher executed restart work.")); }
        catch (InvalidOperationException) { return; }
        throw new InvalidOperationException("Restart left native UI admission open.");
    }

    private static WebViewOptions RestartPage(string nonce) => new()
    {
        ResourceHandler = (request, _) =>
        {
            if (request.Uri.AbsolutePath == "/netwiv-desktop.js") return ValueTask.FromResult(new ResourceResponse(200, "text/javascript", Fixtures.Sdk));
            if (Fixtures.Modules.TryGetValue(request.Uri.AbsolutePath, out byte[]? module)) return ValueTask.FromResult(new ResourceResponse(200, "text/javascript", module));
            string html = "<!doctype html><title>Owned restart</title><script type=module>import {connectDesktopClient,defineEndpoint} from '/netwiv-desktop.js';"
                + "const c=await connectDesktopClient(),e=defineEndpoint('restart-ready'),n='" + nonce + "';"
                + "if(await c.invoke(e,n)!==n)throw Error('restart roundtrip');await c.invoke(e,n+':confirmed');</script>";
            return ValueTask.FromResult(new ResourceResponse(200, "text/html", Encoding.UTF8.GetBytes(html)));
        }
    };

    private sealed class CheckedRestarter(DesktopRestartHandler handler, Action beforeLaunch) : IDesktopRestartHandler
    {
        internal int Calls;
        public void Restart(DesktopRestartPlan plan)
        {
            if (++Calls != 1) throw new InvalidOperationException("The owned restart attempted a recursive launch.");
            beforeLaunch();
            handler.Restart(plan);
        }
    }

    private sealed class RestartLifecycle : IDesktopLifecycle
    {
        internal bool Stopped;
        public ValueTask StartAsync(DesktopSession session, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask StopAsync(DesktopSession session, CancellationToken cancellationToken) { Stopped = true; return ValueTask.CompletedTask; }
    }
}
