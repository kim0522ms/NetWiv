using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using NetWiv.Desktop;
using NetWiv.Desktop.Integration;
using NetWiv.Desktop.Windows;

internal static partial class Program
{
    private static string[] RestartArguments() => ["", "space value", "quote\"value", "literal $(no-shell);&", "한글-λ", "trailing\\"];

    private static DesktopAppIdentity RestartIdentity(string pipe, string nonce, string state, int oldProcess)
        => new("org.netwiv.restart.x" + nonce, "Owned native restart fixture", Environment.ProcessPath!,
            ["--restart-child", pipe, nonce, state, oldProcess.ToString(CultureInfo.InvariantCulture)]);

    private static void RunRestartCheck()
    {
        if (string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "dotnet", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Restart acceptance requires the published application executable.");
        string nonce = Guid.NewGuid().ToString("N"), pipe = "netwiv-restart-" + nonce;
        string state = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "netwiv-owned-restart-" + nonce));
        Directory.CreateDirectory(state);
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
            ReadRestartProof(replacementReader, "replacement-primary", nonce, replacement.Id, identity.Owner, deadline.Token);
            if (old.HasExited) throw new InvalidOperationException("Primary ownership was not proven released before old process exit.");
            using (var acknowledge = new BinaryWriter(server, Encoding.UTF8, leaveOpen: true))
            { acknowledge.Write(nonce); acknowledge.Flush(); }
            old.WaitForExitAsync(deadline.Token).GetAwaiter().GetResult();
            if (old.ExitCode != 0) throw new InvalidOperationException("The old native restart host failed.");
            ReadRestartProof(replacementReader, "replacement-native-stopped", nonce, replacement.Id, identity.Owner, deadline.Token);
            replacement.WaitForExitAsync(deadline.Token).GetAwaiter().GetResult();
            if (replacement.ExitCode != 0) throw new InvalidOperationException("The replacement native application failed.");
        }
        finally
        {
            StopOwnedRestartProcess(replacement);
            StopOwnedRestartProcess(old);
            replacement?.Dispose();
            Directory.Delete(state, recursive: true);
        }
    }

    private static unsafe void AssertRestartExecutable(Process process)
    {
        // Query the exact process handle: MainModule can be null before the new
        // apphost's loader has initialized its module list, especially under AOT.
        char* executable = stackalloc char[4096];
        uint length = 4096;
        if (!QueryFullProcessImageName(process.SafeHandle, 0, executable, ref length))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        if (!string.Equals(Path.GetFullPath(new string(executable, 0, checked((int)length))), Path.GetFullPath(Environment.ProcessPath!), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Restart launched an executable outside the owned application identity.");
    }

    [LibraryImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, char* executable, ref uint length);

    private static void StopOwnedRestartProcess(Process? process)
    {
        if (process is null || process.HasExited) return;
        AssertRestartExecutable(process);
        process.Kill(); // Only this fixture's exact Process object, never a process-tree/name sweep.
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

    private static void RunRestartProcess(string[] arguments)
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
        }
        DesktopAppIdentity identity = RestartIdentity(pipe, nonce, state, oldProcess);
        InstanceAdmission admission = SingleInstanceSession.StartOrForwardAsync(identity, new LaunchActivation([], state), state).GetAwaiter().GetResult();
        if (admission.Forwarded || admission.Primary is null)
            throw new InvalidOperationException("The replacement forwarded to the old instance instead of acquiring primary ownership.");
        if (!restarting) WriteRestartProof(writer, "replacement-primary", nonce, identity.Owner);
        var activation = new SingleInstanceActivation(admission.Primary, new AppIntegrationDeclaration());
        var lifecycle = new RestartLifecycle();
        var backend = new WindowsDesktopBackend();
        var handler = new DesktopRestartHandler(identity);
        string[] mutable = RestartArguments();
        DesktopRestartPlan plan = handler.CreatePlan(mutable);
        mutable[1] = "mutated after plan";
        if (!plan.Arguments.SequenceEqual(RestartArguments())) throw new InvalidOperationException("Restart plan retained mutable arguments.");
        try { handler.Restart(new DesktopRestartPlan(identity.ExecutablePath + ".not-owned", [])); throw new InvalidOperationException("Restart accepted an unowned executable."); }
        catch (ArgumentException) { }
        var ready = Signal();
        DesktopSession? running = null;
        WindowsWindow? native = null;
        nint handle = 0;
        var builder = DesktopApplication.CreateBuilder(backend);
        builder.Lifecycles.Add(activation);
        builder.Lifecycles.Add(lifecycle);
        builder.Endpoints.Add("restart-ready", SmokeJson.Default.String, SmokeJson.Default.String, (value, context, _) =>
        {
            if (context.WindowId != "restart" || context.Origin.Host != "netwiv.localhost") throw new InvalidOperationException("Restart readiness lost native provenance.");
            if (value == nonce + ":confirmed") ready.TrySetResult();
            else if (value != nonce) throw new InvalidOperationException("Unexpected restart readiness nonce.");
            return ValueTask.FromResult(value);
        });
        builder.Permissions.AllowLocal("restart-ready");
        var restarter = new CheckedRestarter(handler, () =>
        {
            AssertRestartNativeStopped(backend, running!, native!, handle, lifecycle);
            WriteRestartProof(writer, "old-native-stopped", nonce, identity.Owner);
        });
        if (restarting) builder.RestartHandler = restarter;
        try
        {
            using DesktopApplication app = builder.Build();
            app.Run(async session =>
            {
                running = session;
                try
                {
                    if (session.CanRestart != restarting) throw new InvalidOperationException("The replacement inherited a restart loop.");
                    DesktopWindow window = await session.CreateWindowAsync(new WindowOptions { Id = "restart", Visible = false }, RestartPage(nonce));
                    native = (WindowsWindow)window.Host;
                    handle = ((INativeWindowHandle)window.Host).Handle;
                    await ready.Task.WaitAsync(TimeSpan.FromSeconds(15));
                    await window.SetTitleAsync("Owned native restart ready");
                    if (restarting) await session.RequestRestartAsync(plan);
                    else await session.StopAsync();
                }
                finally { await session.StopAsync(); }
            });
            AssertRestartNativeStopped(backend, running!, native!, handle, lifecycle);
            if (restarting && restarter.Calls != 1) throw new InvalidOperationException("Restart did not launch exactly once.");
            if (restarting)
            {
                // Keep this process alive, without any native owners, until the
                // replacement proves that lifecycle shutdown released the primary.
                using var acknowledge = new BinaryReader(client, Encoding.UTF8, leaveOpen: true);
                if (acknowledge.ReadString() != nonce) throw new InvalidOperationException("Unexpected replacement ownership acknowledgement.");
            }
            else WriteRestartProof(writer, "replacement-native-stopped", nonce, identity.Owner);
        }
        finally { activation.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }

    private static void AssertRestartNativeStopped(WindowsDesktopBackend backend, DesktopSession session, WindowsWindow native, nint handle, RestartLifecycle lifecycle)
    {
        if (session.State != DesktopSessionState.Stopped || backend.OwnedWindowCount != 0 || !native.NativeClosed.IsCompletedSuccessfully
            || NativeDragFixture.WindowExists(handle) || !lifecycle.Stopped)
            throw new InvalidOperationException("Restart ran before deterministic native/lifecycle teardown.");
        try { session.Dispatcher.Post(() => throw new InvalidOperationException("Stopped dispatcher executed restart work.")); }
        catch (InvalidOperationException) { return; }
        throw new InvalidOperationException("Restart left native UI admission open.");
    }

    private static WebViewOptions RestartPage(string nonce) => new()
    {
        ResourceHandler = (request, _) =>
        {
            if (FrontendAssets.TryGetValue(request.Uri.AbsolutePath, out byte[]? module)) return ValueTask.FromResult(new ResourceResponse(200, "text/javascript", module));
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
