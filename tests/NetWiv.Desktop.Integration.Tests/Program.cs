using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Text;
using System.Xml.Linq;
using Microsoft.Win32;
using NetWiv.Desktop.Integration;
using NetWiv.Desktop;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (args.Length == 4 && args[0] == "--hold-primary")
        {
            await using var primary = (await SingleInstanceSession.StartOrForwardAsync(Identity(args[3], args[1]), new([], args[3]), args[2])).Primary!;
            Console.WriteLine("primary-ready");
            await Task.Delay(Timeout.InfiniteTimeSpan);
            return 1;
        }
        if (args.Length != 0 && args[0] == "--restart-child")
        {
            using var reply = new NamedPipeClientStream(".", args[1], PipeDirection.Out);
            reply.Connect(30000);
            using var writer = new StreamWriter(reply, new UTF8Encoding(false));
            foreach (var argument in args[2..]) writer.WriteLine(argument);
            return 0;
        }
        if (args.Length != 0) return await Child(args);
        var root = Path.Combine(Path.GetTempPath(), "netwiv-integration-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            IdentityAndActivation(root); Pass("validated identity, activation and process argument boundaries");
            RegistrationTransactions(root); Pass("ownership, update/removal, failure rollback and external-change preservation");
            PlatformPlans(root); Pass("Windows/Linux/macOS artifacts and capability boundaries");
            MacBundleValidation(root); Pass("matching application bundle declarations and identity validation");
            NativeRegistration(root); WindowsNotificationShortcutTests.Run(root); Pass("isolated native registration storage, notification shortcut properties and platform cache lifecycle");
            Framing(root); Pass("bounded activation frame parsing and invalid payload rejection");
            await SingleInstance(root); Pass("authenticated same-user cross-process forwarding, queue bounds and shutdown");
            await ActivationTests.Run(root); Pass("ordered application activation, startup readiness, rejection and resident shutdown");
            await Restart(root); Pass("identity-bound explicit restart and literal subprocess arguments");
            Console.WriteLine("PASS: desktop integration (9 groups)");
            return 0;
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void Pass(string name) => Console.WriteLine("PASS: " + name);
    private static void Assert(bool condition) { if (!condition) throw new Exception("Integration assertion failed."); }
    private static void Throws<T>(Action action) where T : Exception
    { try { action(); } catch (T) { return; } throw new Exception("Expected " + typeof(T).Name); }
    private static async Task ThrowsAsync<T>(Func<Task> action) where T : Exception
    { try { await action(); } catch (T) { return; } throw new Exception("Expected " + typeof(T).Name); }
    private static DesktopAppIdentity Identity(string root, string? id = null) => new(id ?? "org.netwiv.integrationtest", "Integration test", Path.Combine(root, "test app"), ["--fixed"]);
    private static AppIntegrationDeclaration Declaration() => new(["netwiv-integration-test"], [new(".nvtest", "application/x-netwiv-integration-test", "Test document")], ["--startup"]);
    private static IntegrationLocations Locations(string root) => new(Path.Combine(root, "data"), Path.Combine(root, "config"), root);

    private static void IdentityAndActivation(string root)
    {
        var identity = Identity(root);
        foreach (var id in new[] { "name", "org..app", "org.a/path", "../escape", "org.app\n" })
            Throws<ArgumentException>(() => Identity(root, id));
        Throws<ArgumentException>(() => new DesktopAppIdentity("org.test.app", "name\nInjected=1", Path.Combine(root, "app")));
        Throws<ArgumentException>(() => new DesktopAppIdentity("org.test.app", "name", "relative"));
        foreach (var scheme in new[] { "http", "file", "Bad", "bad/path", "" }) Throws<ArgumentException>(() => new AppIntegrationDeclaration([scheme]));
        Throws<ArgumentException>(() => new AppIntegrationDeclaration(["app", "app"]));
        Throws<ArgumentException>(() => new AppIntegrationDeclaration(fileAssociations: [new("../bad", "application/test")]));
        var start = identity.CreateStartInfo(["a b", "\"& quoted", "literal;$()"]);
        Assert(!start.UseShellExecute && start.FileName == identity.ExecutablePath && start.Arguments.Length == 0);
        Assert(start.ArgumentList.SequenceEqual(new[] { "--fixed", "a b", "\"& quoted", "literal;$()" }));
        var targets = ActivationParser.Parse(Declaration(), ["netwiv-integration-test://open/item", "relative.nvtest"], root);
        Assert(targets.Protocols.Count == 1 && targets.Files.SequenceEqual(new[] { Path.Combine(root, "relative.nvtest") }));
        Throws<ArgumentException>(() => ActivationParser.Parse(Declaration(), ["https://example.invalid"], root));
        Throws<ArgumentException>(() => ActivationParser.Parse(Declaration(), ["--execute"], root));
        Throws<ArgumentException>(() => ActivationParser.Parse(Declaration(), ["unknown.exe"], root));
    }

    private sealed class MemoryStore : IUserRegistrationStore
    {
        internal readonly Dictionary<string, byte[]> Values = new(StringComparer.Ordinal);
        internal Action<string>? AfterWrite;
        internal int FailWriteAt;
        private int _writes;
        public IDisposable AcquireLock() => new Lease();
        public byte[]? Read(string address) => Values.TryGetValue(address, out var value) ? value.ToArray() : null;
        public void Write(string address, byte[] content)
        {
            Values[address] = content.ToArray(); AfterWrite?.Invoke(address);
            if (++_writes == FailWriteAt) { FailWriteAt = 0; throw new IOException("Synthetic partial-write failure."); }
        }
        public void Delete(string address) => Values.Remove(address);
        private sealed class Lease : IDisposable { public void Dispose() { } }
    }

    private static void RegistrationTransactions(string root)
    {
        var identity = Identity(root);
        var plan = RegistrationPlans.Create(identity, Declaration(), IntegrationPlatform.Windows, Locations(root), () => { });
        var store = new MemoryStore(); var registration = new AppRegistration(store);
        registration.Apply(plan); Assert(registration.IsApplied(plan));
        registration.Apply(plan); Assert(registration.IsApplied(plan));
        var previous = store.Values.ToDictionary(x => x.Key, x => x.Value.ToArray());
        var changedInstallation = RegistrationPlans.Create(new DesktopAppIdentity(identity.Identifier, identity.DisplayName, Path.Combine(root, "other")), Declaration(), IntegrationPlatform.Windows, Locations(root), () => { });
        Throws<IOException>(() => registration.Apply(changedInstallation));
        Throws<IOException>(() => registration.Remove(changedInstallation));
        Assert(previous.All(x => store.Values[x.Key].SequenceEqual(x.Value)));
        var withoutStartup = RegistrationPlans.Create(identity, new AppIntegrationDeclaration(Declaration().Protocols, Declaration().FileAssociations), IntegrationPlatform.Windows, Locations(root), () => { });
        registration.Apply(withoutStartup);
        Assert(registration.IsApplied(withoutStartup) && !store.Values.Keys.Any(key => key.Contains("CurrentVersion\\Run", StringComparison.Ordinal)));
        registration.Remove(withoutStartup); Assert(store.Values.Count == 0);
        registration.Remove(withoutStartup);
        store.Values[plan.Artifacts[0].Address] = "foreign"u8.ToArray();
        Throws<IOException>(() => registration.Apply(plan)); Assert(store.Values.Count == 1);
        store.Values.Clear();
        var partial = new MemoryStore { FailWriteAt = 2 };
        Throws<IOException>(() => new AppRegistration(partial).Apply(plan)); Assert(partial.Values.Count == 0);
        var refreshCount = 0;
        var refreshFailure = RegistrationPlans.Create(identity, Declaration(), IntegrationPlatform.Windows, Locations(root), () => { if (++refreshCount == 1) throw new IOException("Synthetic refresh failure."); });
        Throws<IOException>(() => registration.Apply(refreshFailure)); Assert(store.Values.Count == 0 && refreshCount == 2);
        registration.Apply(plan);
        store.Values[plan.Artifacts[0].Address] = "external-update"u8.ToArray();
        Assert(!registration.IsApplied(plan));
        Throws<IOException>(() => registration.Remove(plan));
        Assert(store.Values[plan.Artifacts[0].Address].AsSpan().SequenceEqual("external-update"u8));
        var conflict = new MemoryStore(); var conflictRegistration = new AppRegistration(conflict);
        var first = plan.Artifacts[0].Address;
        conflict.AfterWrite = address => { if (address == first) { conflict.Values[first] = "concurrent"u8.ToArray(); conflict.AfterWrite = null; throw new IOException("Synthetic external update."); } };
        Throws<AggregateException>(() => conflictRegistration.Apply(plan));
        Assert(conflict.Values[first].AsSpan().SequenceEqual("concurrent"u8));
    }

    private static void PlatformPlans(string root)
    {
        var identity = Identity(root);
        var windows = RegistrationPlans.Create(identity, Declaration(), IntegrationPlatform.Windows, Locations(root), () => { });
        Assert(windows.Artifacts.Any(x => x.Address.Contains("OpenWithProgids", StringComparison.Ordinal)));
        Assert(windows.Artifacts.Any(x => x.Address.Contains("URLAssociations", StringComparison.Ordinal)));
        Assert(!windows.Artifacts.Any(x => x.Address.Contains("UserChoice", StringComparison.Ordinal)));
        Assert(windows.Artifacts.All(x => !x.Address.StartsWith("registry:Software\\Classes\\netwiv-integration-test|", StringComparison.Ordinal)));
        Assert(windows.Artifacts.Any(x => Encoding.UTF8.GetString(x.Content).Contains(identity.Owner, StringComparison.Ordinal)));
        var linux = RegistrationPlans.Create(identity, Declaration(), IntegrationPlatform.Linux, Locations(root), () => { });
        Assert(linux.Artifacts.Count == 3);
        var desktop = Encoding.UTF8.GetString(linux.Artifacts.First(x => x.Address.Contains("applications", StringComparison.Ordinal)).Content);
        Assert(desktop.Contains(" %U\n", StringComparison.Ordinal) && desktop.Contains("x-scheme-handler/netwiv-integration-test;", StringComparison.Ordinal));
        Assert(RegistrationPlans.QuoteDesktop("a\\b\"$`%") == "\"a\\\\\\\\b\\\\\"\\\\$\\\\`%%\"");
        Assert(RegistrationPlans.QuoteWindows("tail\\") == "\"tail\\\\\"");
        Assert(XDocument.Parse(Encoding.UTF8.GetString(linux.Artifacts.Single(x => x.Address.EndsWith(".xml", StringComparison.Ordinal)).Content)).Root is not null);
        var mac = RegistrationPlans.Create(identity, new AppIntegrationDeclaration(autostartArguments: ["a b", "&literal"]), IntegrationPlatform.MacOS, Locations(root));
        var plist = XDocument.Parse(Encoding.UTF8.GetString(mac.Artifacts.Single().Content));
        Assert(plist.Descendants("array").Single().Elements("string").Select(x => x.Value).SequenceEqual(new[] { identity.ExecutablePath, "--fixed", "a b", "&literal" }));
        Assert(RegistrationPlans.Capabilities(IntegrationPlatform.MacOS).RuntimeProtocolRemoval == false);
        Throws<PlatformNotSupportedException>(() => RegistrationPlans.Create(identity, Declaration(), IntegrationPlatform.MacOS, Locations(root)));
    }

    private static void MacBundleValidation(string root)
    {
        var bundle = Path.Combine(root, "Synthetic.app"); var contents = Path.Combine(bundle, "Contents");
        Directory.CreateDirectory(Path.Combine(contents, "MacOS"));
        var identity = new DesktopAppIdentity("org.netwiv.mactest", "Test", Path.Combine(contents, "MacOS", "Test"));
        File.WriteAllBytes(identity.ExecutablePath, []);
        var plist = new XDocument(new XElement("plist", new XElement("dict",
            new XElement("key", "CFBundleIdentifier"), new XElement("string", identity.Identifier),
            new XElement("key", "CFBundleExecutable"), new XElement("string", "Test"),
            new XElement("key", "CFBundleURLTypes"), new XElement("array", new XElement("dict", new XElement("key", "CFBundleURLSchemes"), new XElement("array", new XElement("string", "netwiv-integration-test")))),
            new XElement("key", "CFBundleDocumentTypes"), new XElement("array", new XElement("dict", new XElement("key", "CFBundleTypeExtensions"), new XElement("array", new XElement("string", "nvtest")),
                new XElement("key", "CFBundleTypeMIMETypes"), new XElement("array", new XElement("string", "application/x-netwiv-integration-test")))))));
        plist.Save(Path.Combine(contents, "Info.plist"));
        RegistrationPlans.ValidateMacBundle(identity, Declaration(), bundle);
        Throws<InvalidDataException>(() => RegistrationPlans.ValidateMacBundle(identity, new AppIntegrationDeclaration(), bundle));
        Throws<InvalidDataException>(() => RegistrationPlans.ValidateMacBundle(Identity(root), Declaration(), bundle));
    }

    private static void NativeRegistration(string root)
    {
        var identity = Identity(root, "org.netwiv.test" + Guid.NewGuid().ToString("N"));
        var locations = Locations(Path.Combine(root, "native-registration"));
        var prefix = @"Software\NetWiv\IntegrationTests\" + Guid.NewGuid().ToString("N");
        var store = new UserRegistrationStore(Path.Combine(root, "registration-state"), prefix);
        var platform = OperatingSystem.IsWindows() ? IntegrationPlatform.Windows : OperatingSystem.IsLinux() ? IntegrationPlatform.Linux : IntegrationPlatform.MacOS;
        var declaration = platform == IntegrationPlatform.MacOS ? new AppIntegrationDeclaration(autostartArguments: ["--synthetic"]) : Declaration();
        var plan = RegistrationPlans.Create(identity, declaration, platform, locations, OperatingSystem.IsLinux() ? null : () => { });
        try
        {
            var registration = new AppRegistration(store);
            registration.Apply(plan); Assert(registration.IsApplied(plan));
            if (OperatingSystem.IsLinux())
            {
                RegistrationPlans.Run("desktop-file-validate", Path.Combine(locations.DataDirectory, "applications", identity.Identifier + ".desktop"));
                Assert(File.Exists(Path.Combine(locations.DataDirectory, "applications", "mimeinfo.cache")));
                Assert(File.Exists(Path.Combine(locations.DataDirectory, "mime", "mime.cache")));
            }
            if (OperatingSystem.IsWindows())
            {
                using var key = Registry.CurrentUser.OpenSubKey(prefix + @"\Software\RegisteredApplications");
                Assert(key?.GetValue(identity.Identifier) as string == @"Software\" + identity.Identifier + @"\Capabilities");
            }
            registration.Remove(plan); Assert(!registration.IsApplied(plan));
            Assert(plan.Artifacts.All(x => store.Read(x.Address) is null));
        }
        finally { if (OperatingSystem.IsWindows()) Registry.CurrentUser.DeleteSubKeyTree(prefix, false); }
    }

    private static void Framing(string root)
    {
        var frame = SingleInstanceSession.Encode(new(["one", "two words", "한글"], root));
        Assert(BinaryPrimitives.ReadInt32LittleEndian(frame) == frame.Length - 4);
        var decoded = SingleInstanceSession.Decode(frame[4..]);
        Assert(decoded.Arguments.SequenceEqual(new[] { "one", "two words", "한글" }) && decoded.WorkingDirectory == root);
        foreach (var invalid in new[] { Array.Empty<byte>(), new byte[7], frame[4..^1], frame[4..].Concat(new byte[1]).ToArray(), new byte[SingleInstanceSession.MaximumFrame + 1] })
            Throws<InvalidDataException>(() => SingleInstanceSession.Decode(invalid));
        Throws<ArgumentException>(() => SingleInstanceSession.Encode(new(Enumerable.Repeat("long" + new string('a', 8000), 20).ToArray(), root)));
        Throws<ArgumentException>(() => SingleInstanceSession.Encode(new(["bad\0value"], root)));
    }

    private static async Task SingleInstance(string root)
    {
        PipeIdentityTests.Run();
        var identifier = "org.netwiv.instance" + Guid.NewGuid().ToString("N");
        var identity = Identity(root, identifier); var state = Path.Combine(root, "instances");
        using var canceled = new CancellationTokenSource(); canceled.Cancel();
        await ThrowsAsync<OperationCanceledException>(() => SingleInstanceSession.StartOrForwardAsync(identity, new([], root), state, canceled.Token));
        Assert(!Directory.Exists(state));
        var admission = await SingleInstanceSession.StartOrForwardAsync(identity, new([], root), state);
        Assert(admission.Primary is not null && !admission.Forwarded);
        await using (var primary = admission.Primary!)
        {
            using (var truncated = new NamedPipeClientStream(".", primary.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
            {
                await truncated.ConnectAsync(5000);
                await truncated.WriteAsync(new byte[] { 8 });
            }
            using (var invalid = new NamedPipeClientStream(".", primary.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
            {
                await invalid.ConnectAsync(5000);
                var prefix = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(prefix, int.MaxValue);
                await invalid.WriteAsync(prefix);
            }
            using var timeout = new CancellationTokenSource(Observation.Limit);
            await using var reader = primary.Activations(timeout.Token).GetAsyncEnumerator();
            var next = reader.MoveNextAsync().AsTask();
            Assert(await RunChild(identifier, state, root) == 0);
            Assert(await next && reader.Current.Arguments.SequenceEqual(new[] { "netwiv-integration-test://second", "file with spaces.nvtest" }));
            for (var index = 0; index < 32; index++)
            {
                var forwarded = await SingleInstanceSession.StartOrForwardAsync(identity, new([index.ToString()], root), state);
                Assert(forwarded.Forwarded);
            }
            await ThrowsAsync<IOException>(() => SingleInstanceSession.StartOrForwardAsync(identity, new(["overflow"], root), state));
            for (var index = 0; index < 32; index++) { Assert(await reader.MoveNextAsync()); Assert(reader.Current.Arguments[0] == index.ToString()); }
            await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => primary.DisposeAsync().AsTask()));
            Assert(!await reader.MoveNextAsync());
        }
        var replacement = await SingleInstanceSession.StartOrForwardAsync(identity, new([], root), state);
        Assert(replacement.Primary is not null); await replacement.Primary!.DisposeAsync();
        await DelayedLockRelease(root);
        if (OperatingSystem.IsWindows()) await DelayedPipeRelease(root);
        await CrashRecovery(root);
    }

    private static async Task DelayedLockRelease(string root)
    {
        var identity = Identity(root, "org.netwiv.delayed" + Guid.NewGuid().ToString("N"));
        var state = Path.Combine(root, "delayed-release");
        var first = await SingleInstanceSession.StartOrForwardAsync(identity, new([], root), state);
        await first.Primary!.DisposeAsync();

        // Model a dead listener whose exclusive file handle outlives the pipe.
        Task<InstanceAdmission> pending;
        var aliases = Directory.GetFiles(state, "*.lock");
        Assert(aliases.Length == 2);
        using (File.Open(aliases[0], FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            pending = SingleInstanceSession.StartOrForwardAsync(identity, new([], root), state);
            Assert(!pending.IsCompleted);
        }
        var replacement = await pending;
        Assert(replacement.Primary is not null && !replacement.Forwarded);
        await replacement.Primary!.DisposeAsync();
    }

    private static async Task DelayedPipeRelease(string root)
    {
        var identity = Identity(root, "org.netwiv.delayed" + Guid.NewGuid().ToString("N"));
        var state = Path.Combine(root, "delayed-pipe");
        var first = await SingleInstanceSession.StartOrForwardAsync(identity, new([], root), state);
        var name = first.Primary!.PipeName;
        await first.Primary.DisposeAsync();

        // Model a dead primary whose pipe handle outlives its file locks.
        using var canceled = new CancellationTokenSource();
        Task<InstanceAdmission> pending;
        using (new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
        {
            var abandoned = SingleInstanceSession.StartOrForwardAsync(identity, new([], root), state, canceled.Token);
            Assert(!abandoned.IsCompleted);
            canceled.Cancel();
            await ThrowsAsync<OperationCanceledException>(() => abandoned);
            pending = SingleInstanceSession.StartOrForwardAsync(identity, new([], root), state);
            Assert(!pending.IsCompleted);
        }
        var replacement = await pending;
        Assert(replacement.Primary is not null && !replacement.Forwarded);
        await replacement.Primary!.DisposeAsync();
    }

    private static async Task CrashRecovery(string root)
    {
        var identifier = "org.netwiv.crashed" + Guid.NewGuid().ToString("N");
        var state = Path.Combine(root, "crashed-primary");
        var start = ChildStartInfo(["--hold-primary", identifier, state, root]);
        start.RedirectStandardOutput = true;
        using var child = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(Observation.Limit);
        try
        {
            Assert(await child.StandardOutput.ReadLineAsync(timeout.Token) == "primary-ready");
            child.Kill(); await child.WaitForExitAsync(timeout.Token);
            // Windows may signal exit before closing the child's pipe and lock handles.
            // Establish lock availability independently, then make exactly one admission attempt.
            if (OperatingSystem.IsWindows())
            {
                var locks = Directory.GetFiles(state, "*.lock");
                Assert(locks.Length == 2);
                foreach (var path in locks)
                {
                    var spin = new SpinWait();
                    while (true)
                    {
                        timeout.Token.ThrowIfCancellationRequested();
                        try { using var lease = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None); break; }
                        catch (IOException error) when ((error.HResult & 0xffff) == 32) { spin.SpinOnce(); }
                    }
                }
            }
            var replacement = await SingleInstanceSession.StartOrForwardAsync(Identity(root, identifier), new([], root), state, timeout.Token);
            Assert(replacement.Primary is not null);
            await replacement.Primary!.DisposeAsync();
        }
        finally
        {
            if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync(); }
        }
    }

    private static async Task<int> RunChild(string identifier, string state, string root)
        => await RunProcess([identifier, state, root]);

    private static async Task<int> RunProcess(string[] arguments)
    {
        using var process = Process.Start(ChildStartInfo(arguments))!; using var timeout = new CancellationTokenSource(Observation.Limit);
        await process.WaitForExitAsync(timeout.Token); return process.ExitCode;
    }

    private static ProcessStartInfo ChildStartInfo(string[] arguments)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
        if (RuntimeFeature.IsDynamicCodeSupported && Path.GetFileNameWithoutExtension(Environment.ProcessPath!).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "NetWiv.Desktop.Integration.Tests.dll"));
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        return info;
    }

    private static async Task<int> Child(string[] args)
    {
        var result = await SingleInstanceSession.StartOrForwardAsync(Identity(args[2], args[0]), new(["netwiv-integration-test://second", "file with spaces.nvtest"], args[2]), args[1]);
        if (result.Primary is not null) { await result.Primary.DisposeAsync(); return 1; }
        return result.Forwarded ? 0 : 2;
    }

    private static async Task Restart(string root)
    {
        var output = "restart-" + Guid.NewGuid().ToString("N");
        using var reply = new NamedPipeServerStream(output, PipeDirection.In, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        List<string> fixedArguments = [];
        if (RuntimeFeature.IsDynamicCodeSupported && Path.GetFileNameWithoutExtension(Environment.ProcessPath!).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            fixedArguments.Add(Path.Combine(AppContext.BaseDirectory, "NetWiv.Desktop.Integration.Tests.dll"));
        fixedArguments.Add("--restart-child"); fixedArguments.Add(output);
        var identity = new DesktopAppIdentity("org.netwiv.restarttest", "Restart fixture", Environment.ProcessPath!, fixedArguments);
        var handler = new DesktopRestartHandler(identity);
        var arguments = new[] { "a b", "quote\"value", "$(literal);&", "한글", "trailing\\" };
        var plan = handler.CreatePlan(arguments);
        arguments[0] = "mutated";
        Assert(plan.Arguments[0] == "a b");
        Throws<ArgumentException>(() => handler.Restart(new DesktopRestartPlan(Path.Combine(root, "another-application"), [])));
        Throws<ArgumentException>(() => handler.CreatePlan(["invalid\0argument"]));
        Assert(!reply.IsConnected);
        using var timeout = new CancellationTokenSource(Observation.Limit);
        var connected = reply.WaitForConnectionAsync(timeout.Token);
        handler.Restart(plan);
        await connected;
        using var reader = new StreamReader(reply);
        var received = new List<string>();
        while (await reader.ReadLineAsync(timeout.Token) is { } argument) received.Add(argument);
        Assert(received.SequenceEqual(new[] { "a b", "quote\"value", "$(literal);&", "한글", "trailing\\" }));
    }
}
