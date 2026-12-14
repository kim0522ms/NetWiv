using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using NetWiv.Desktop;
using NetWiv.Desktop.Services;

internal static unsafe partial class WindowsClipboardNativeTests
{
    internal static void Run(bool child)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (child)
        {
            var exit = 0;
            try
            {
                var checks = RunPrivate();
                Console.WriteLine($"PASS {checks}: private noninteractive Windows clipboard Win32 ABI (no user clipboard access or external-application interoperability claim)");
            }
            catch (Exception error) { Console.Error.WriteLine("FAIL: private clipboard fixture: " + error.GetType().Name + ": " + error.Message); exit = 1; }
            Environment.Exit(exit);
        }
        var executable = Path.GetFullPath(Environment.ProcessPath ?? throw new InvalidOperationException("A published apphost is required."));
        if (!File.Exists(executable) || !Path.GetFileName(executable).Equals("NetWiv.Desktop.Services.Tests.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Run the published managed or NativeAOT apphost for the private clipboard fixture.");
        var options = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        options.ArgumentList.Add("--clipboard-private-child");
        using var process = Process.Start(options) ?? throw new InvalidOperationException("The private clipboard child did not start.");
        var output = process.StandardOutput.ReadToEndAsync(); var errors = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(20_000))
        {
            process.Kill(entireProcessTree: true); process.WaitForExit();
            throw new TimeoutException("The owned private clipboard child timed out.");
        }
        Console.Write(output.GetAwaiter().GetResult()); Console.Error.Write(errors.GetAwaiter().GetResult());
        Check.That(process.ExitCode == 0, "The isolated native clipboard checks failed; the user clipboard was never used as a fallback.");
    }

    private static int RunPrivate()
    {
        using var isolation = new PrivateStation();
        using var wake = new AutoResetEvent(false);
        var dispatcher = new QueuedUiDispatcher(() => wake.Set());
        using var services = new WindowsDesktopServices(dispatcher);
        var owner = CreateWindow();
        var checks = 0;
        void Verify(bool condition, string label) { Check.That(condition, label); checks++; Console.WriteLine("PASS: " + label); }
        void Wait(Task operation) => Pump(operation, dispatcher, wake);
        T Result<T>(ValueTask<T> operation) { var task = operation.AsTask(); Wait(task); return task.GetAwaiter().GetResult(); }
        void WriteText(string value) => Wait(services.WriteClipboardTextAsync(value).AsTask());
        try
        {
            isolation.Verify();
            const string text = "Synthetic 한국어 🧪 café\r\nsecond line";
            WriteText(text);
            Verify(Result(services.ReadClipboardTextAsync()) == text, "native UTF-16 clipboard preserves Unicode and line endings");
            Verify(ReadRaw(owner, 13).AsSpan(0, Encoding.Unicode.GetByteCount(text) + 2).SequenceEqual(Encoding.Unicode.GetBytes(text + '\0')),
                "native CF_UNICODETEXT contains the requested terminated UTF-16 bytes");
            WriteText(""); Verify(Result(services.ReadClipboardTextAsync()) == "", "native clipboard distinguishes empty text from absent text");
            var sequence = GetClipboardSequenceNumber();
            Check.Throws<ArgumentException>(() => services.WriteClipboardTextAsync("bad\0text"));
            Verify(GetClipboardSequenceNumber() == sequence, "invalid text is rejected before any clipboard mutation");

            const string html = "<b>한글 🧪 café</b> StartFragment: literal";
            Wait(services.WriteClipboardHtmlAsync(html).AsTask());
            Verify(Result(services.ReadClipboardHtmlAsync()) == html && Result(services.ReadClipboardTextAsync()) is null,
                "native CF_HTML round trip preserves Unicode and replaces prior text");
            var htmlBytes = ReadRaw(owner, RegisterClipboardFormatW("HTML Format"));
            var header = Encoding.ASCII.GetString(htmlBytes.AsSpan(0, Math.Min(htmlBytes.Length, 150)));
            int Offset(string name) => int.Parse(header.Split("\r\n").Single(line => line.StartsWith(name, StringComparison.Ordinal)).AsSpan(name.Length), System.Globalization.CultureInfo.InvariantCulture);
            var first = Offset("StartFragment:"); var last = Offset("EndFragment:");
            Verify(htmlBytes.AsSpan(first, last - first).SequenceEqual(Encoding.UTF8.GetBytes(html)), "native CF_HTML offsets identify exact UTF-8 fragment bytes");
            WriteRaw(owner, RegisterClipboardFormatW("HTML Format"), "StartFragment:9999\r\nEndFragment:10000\r\n"u8.ToArray());
            Check.Throws<InvalidDataException>(() => Result(services.ReadClipboardHtmlAsync()));
            Verify(true, "native malformed CF_HTML is rejected and releases its clipboard lock");

            var image = new PixelBuffer(2, 2, [17, 34, 51, 255, 10, 20, 30, 128, 63, 127, 191, 0, 4, 5, 6, 1]);
            Wait(services.WriteClipboardImageAsync(image).AsTask());
            var rawImage = ReadRaw(owner, 17);
            Verify(BinaryPrimitives.ReadInt32LittleEndian(rawImage) == 124 && BinaryPrimitives.ReadInt32LittleEndian(rawImage.AsSpan(8)) == -2
                && rawImage.AsSpan(124, 8).SequenceEqual(new byte[] { 51, 34, 17, 255, 30, 20, 10, 128 }),
                "native CF_DIBV5 exposes top-down BGRA pixels and explicit alpha");
            var copied = Result(services.ReadClipboardImageAsync());
            Verify(copied is not null && copied.Width == 2 && copied.Height == 2 && copied.Pixels.Span.SequenceEqual(image.Pixels.Span),
                "native clipboard image round trip preserves exact straight RGBA including low and zero alpha");
            var dib = new byte[56];
            BinaryPrimitives.WriteInt32LittleEndian(dib, 40); BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(4), 1);
            BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(8), 2); BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(12), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(14), 24);
            dib[40] = 3; dib[41] = 2; dib[42] = 1; dib[44] = 6; dib[45] = 5; dib[46] = 4;
            WriteRaw(owner, 8, dib);
            copied = Result(services.ReadClipboardImageAsync());
            Verify(copied is not null && copied.Width == 1 && copied.Height == 2 && copied.Pixels.Span.SequenceEqual(new byte[] { 4, 5, 6, 255, 1, 2, 3, 255 }),
                "native CF_DIB fallback handles bottom-up BGR24 row padding");
            WriteRaw(owner, 17, dib[..40]);
            Check.Throws<InvalidDataException>(() => Result(services.ReadClipboardImageAsync()));
            Verify(true, "native malformed DIB is rejected without retaining its global-memory or clipboard lock");

            WriteText("owned contention sentinel");
            using (var held = new ClipboardLock(isolation))
            {
                var operation = services.WriteClipboardTextAsync("after native lock").AsTask();
                dispatcher.Drain();
                Verify(!operation.IsCompleted, "actual OpenClipboard contention yields asynchronous retry");
                held.Release(); Wait(operation);
            }
            Verify(Result(services.ReadClipboardTextAsync()) == "after native lock", "native write succeeds after the owned clipboard lock is released");
            using (var held = new ClipboardLock(isolation))
            {
                sequence = GetClipboardSequenceNumber();
                Check.Throws<System.ComponentModel.Win32Exception>(() => Wait(services.WriteClipboardTextAsync("never admitted").AsTask()));
                Verify(GetClipboardSequenceNumber() == sequence, "bounded native busy failure leaves the existing synthetic clipboard unchanged");
            }
            using (var held = new ClipboardLock(isolation))
            using (var cancellation = new CancellationTokenSource())
            {
                sequence = GetClipboardSequenceNumber();
                var operation = services.WriteClipboardTextAsync("cancelled retry", cancellation.Token).AsTask();
                dispatcher.Drain(); cancellation.Cancel();
                Check.Throws<OperationCanceledException>(() => Wait(operation));
                Verify(GetClipboardSequenceNumber() == sequence, "cancelling a busy native retry does not mutate the clipboard");
            }
            using (var cancellation = new CancellationTokenSource())
            {
                cancellation.Cancel(); sequence = GetClipboardSequenceNumber();
                Check.Throws<OperationCanceledException>(() => Wait(services.ClearClipboardAsync(cancellation.Token).AsTask()));
                Verify(GetClipboardSequenceNumber() == sequence, "before-admission cancellation cannot clear the native clipboard");
            }
            using (var producer = new WindowsDesktopServices(dispatcher)) Wait(producer.WriteClipboardImageAsync(image).AsTask());
            copied = Result(services.ReadClipboardImageAsync());
            Verify(copied is not null && copied.Pixels.Span.SequenceEqual(image.Pixels.Span), "OS-owned image data survives disposal of its producer service");
            Wait(services.ClearClipboardAsync().AsTask());
            Verify(Result(services.ReadClipboardTextAsync()) is null && Result(services.ReadClipboardHtmlAsync()) is null && Result(services.ReadClipboardImageAsync()) is null,
                "explicit native clear removes synthetic text, HTML and image formats");
        }
        finally
        {
            // Cleanup must happen while still in the private station, even on failure.
            isolation.Verify();
            try { Wait(services.ClearClipboardAsync().AsTask()); }
            finally { DestroyWindow(owner); }
        }
        return checks;
    }

    [LibraryImport("user32", SetLastError = true)]
    private static partial uint MsgWaitForMultipleObjectsEx(uint count, nint* handles, uint milliseconds, uint mask, uint flags);

    private static void Pump(Task operation, QueuedUiDispatcher dispatcher, AutoResetEvent wake)
    {
        var completion = ((IAsyncResult)operation).AsyncWaitHandle;
        nint* handles = stackalloc nint[] { wake.SafeWaitHandle.DangerousGetHandle(), completion.SafeWaitHandle.DangerousGetHandle() };
        var elapsed = Stopwatch.StartNew();
        while (!operation.IsCompleted)
        {
            if (elapsed.Elapsed > TimeSpan.FromSeconds(5)) throw new TimeoutException("The owned clipboard operation did not complete.");
            dispatcher.Drain();
            while (PeekMessageW(out var message, 0, 0, 0, 1)) { TranslateMessage(ref message); DispatchMessageW(ref message); }
            if (!operation.IsCompleted)
            {
                // QS_ALLINPUT | MWMO_INPUTAVAILABLE: wake for the operation, dispatcher or native messages.
                var result = MsgWaitForMultipleObjectsEx(2, handles, 5000, 0x04FF, 0x0004);
                if (result == uint.MaxValue) throw Failure("MsgWaitForMultipleObjectsEx");
            }
        }
        GC.KeepAlive(completion);
        operation.GetAwaiter().GetResult();
    }
    private static nint CreateWindow()
    {
        var window = CreateWindowExW(0, "STATIC", "", 0x80000000, 0, 0, 0, 0, 0, 0, 0, 0);
        if (window == 0) throw Failure("CreateWindowEx");
        return window;
    }
    private static byte[] ReadRaw(nint owner, uint format)
    {
        if (!OpenClipboard(owner)) throw Failure("OpenClipboard");
        try
        {
            var memory = GetClipboardData(format); if (memory == 0) throw Failure("GetClipboardData");
            var size = GlobalSize(memory); if (size > 1_048_576) throw new InvalidDataException("The synthetic clipboard block exceeded its fixture bound.");
            var pointer = GlobalLock(memory); if (pointer == 0) throw Failure("GlobalLock");
            try { return new ReadOnlySpan<byte>((void*)pointer, (int)size).ToArray(); }
            finally { GlobalUnlock(memory); }
        }
        finally { CloseClipboard(); }
    }
    private static void WriteRaw(nint owner, uint format, byte[] bytes)
    {
        var attempt = WindowsClipboard.Write(owner, format, bytes);
        if (!attempt.Opened) throw new InvalidOperationException("The owned synthetic format could not be published.");
    }
    private static Exception Failure(string call) => new InvalidOperationException(call + " failed with native error " + Marshal.GetLastPInvokeError());

    private sealed class ClipboardLock : IDisposable
    {
        private readonly ManualResetEventSlim ready = new(), release = new();
        private readonly Thread thread;
        private Exception? failure;
        internal ClipboardLock(PrivateStation isolation)
        {
            thread = new Thread(() =>
            {
                nint window = 0; var opened = false;
                try
                {
                    isolation.EnterWorker(); window = CreateWindow();
                    if (!OpenClipboard(window)) throw Failure("OpenClipboard contender");
                    opened = true; ready.Set();
                    if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("The owned clipboard lock was not released.");
                }
                catch (Exception error) { failure = error; ready.Set(); }
                finally { if (opened) CloseClipboard(); if (window != 0) DestroyWindow(window); }
            }) { IsBackground = true };
            thread.Start();
            try
            {
                if (!ready.Wait(TimeSpan.FromSeconds(3))) throw new TimeoutException("The owned clipboard contender did not start.");
                if (failure is not null) throw failure;
            }
            catch { Dispose(); throw; }
        }
        internal void Release()
        {
            release.Set();
            if (!thread.Join(TimeSpan.FromSeconds(10)))
            {
                // Do not restore a process-wide station while an owned worker
                // could still call a clipboard API. Exit this isolated child.
                Console.Error.WriteLine("FAIL: owned clipboard contender did not stop; private child exiting without station restoration.");
                Environment.Exit(1);
            }
        }
        public void Dispose()
        {
            Release();
            ready.Dispose(); release.Dispose();
            if (failure is not null) throw failure;
        }
    }

    private sealed class PrivateStation : IDisposable
    {
        private readonly nint originalStation = GetProcessWindowStation(), originalDesktop = GetThreadDesktop(GetCurrentThreadId());
        private readonly string stationName, desktopName = "NetWiv-Clipboard-" + Guid.NewGuid().ToString("N");
        private nint station, desktop;
        private bool assigned;
        internal PrivateStation()
        {
            if (originalStation == 0 || originalDesktop == 0) throw Failure("Get original station/desktop");
            // Named creation supports administrator-member CI tokens without an
            // elevation prompt. On access denial, try only exclusive OS naming.
            // Never open an existing station; the OS-generated name stays private.
            station = CreateWindowStationW("NetWiv-Clipboard-" + Guid.NewGuid().ToString("N"), 1, 0x37F, 0);
            if (station == 0 && Marshal.GetLastPInvokeError() == 5)
                station = CreateWindowStationW(null, 1, 0x37F, 0); // CWF_CREATE_ONLY.
            if (station == 0) throw Failure("CreateWindowStation");
            try
            {
                stationName = Name(station);
                if (!SetProcessWindowStation(station)) throw Failure("SetProcessWindowStation");
                assigned = true;
                desktop = CreateDesktopW(desktopName, 0, 0, 0, 0x1FF, 0);
                if (desktop == 0) throw Failure("CreateDesktop");
                if (!SetThreadDesktop(desktop)) throw Failure("SetThreadDesktop");
                Verify();
            }
            catch { Dispose(); throw; }
        }
        internal void EnterWorker() { if (!SetThreadDesktop(desktop)) throw Failure("SetThreadDesktop contender"); Verify(); }
        internal void Verify()
        {
            if (Name(GetProcessWindowStation()) != stationName || Name(GetThreadDesktop(GetCurrentThreadId())) != desktopName)
                throw new InvalidOperationException("Private clipboard station/desktop identity did not match; no fallback is permitted.");
            var flags = new UserObjectFlags();
            if (!GetUserObjectInformationW(GetProcessWindowStation(), 1, (nint)(&flags), (uint)sizeof(UserObjectFlags), out _) || (flags.Flags & 1) != 0)
                throw new InvalidOperationException("The fixture station must be noninteractive.");
        }
        private static string Name(nint handle)
        {
            var buffer = stackalloc char[128];
            if (handle == 0 || !GetUserObjectInformationW(handle, 2, (nint)buffer, 256, out _)) throw Failure("GetUserObjectInformation");
            var name = new ReadOnlySpan<char>(buffer, 128); var end = name.IndexOf('\0');
            if (end < 0) throw new InvalidOperationException("The private object name was not terminated.");
            return new string(name[..end]);
        }
        public void Dispose()
        {
            // All owned windows and workers have stopped before this scope ends.
            // Restore process association first: SetThreadDesktop requires a
            // desktop belonging to the process's assigned window station.
            if (assigned)
            {
                if (!SetProcessWindowStation(originalStation)) throw Failure("Restore process station");
                if (!SetThreadDesktop(originalDesktop)) throw Failure("Restore thread desktop");
                assigned = false;
            }
            if (desktop != 0) { if (!CloseDesktop(desktop)) throw Failure("CloseDesktop"); desktop = 0; }
            if (station != 0) { if (!CloseWindowStation(station)) throw Failure("CloseWindowStation"); station = 0; }
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct UserObjectFlags { internal int Inherit, Reserved; internal uint Flags; }
    [StructLayout(LayoutKind.Sequential)] private struct Message { internal nint Window; internal uint Code; internal nuint WParam; internal nint LParam; internal uint Time; internal int X, Y; internal uint Private; }
    [LibraryImport("user32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)] private static partial nint CreateWindowStationW(string? name, uint flags, uint access, nint security);
    [LibraryImport("user32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetProcessWindowStation(nint station);
    [LibraryImport("user32")] private static partial nint GetProcessWindowStation();
    [LibraryImport("user32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)] private static partial nint CreateDesktopW(string name, nint device, nint mode, uint flags, uint access, nint security);
    [LibraryImport("user32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetThreadDesktop(nint desktop);
    [LibraryImport("user32")] private static partial nint GetThreadDesktop(uint thread);
    [LibraryImport("kernel32")] private static partial uint GetCurrentThreadId();
    [LibraryImport("user32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetUserObjectInformationW(nint handle, int index, nint buffer, uint length, out uint needed);
    [LibraryImport("user32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool CloseDesktop(nint desktop);
    [LibraryImport("user32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool CloseWindowStation(nint station);
    [LibraryImport("user32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)] private static partial nint CreateWindowExW(uint extended, string type, string title, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint argument);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DestroyWindow(nint window);
    [LibraryImport("user32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool OpenClipboard(nint owner);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool CloseClipboard();
    [LibraryImport("user32")] private static partial uint GetClipboardSequenceNumber();
    [LibraryImport("user32", SetLastError = true)] private static partial nint GetClipboardData(uint format);
    [LibraryImport("user32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)] private static partial uint RegisterClipboardFormatW(string name);
    [LibraryImport("kernel32", SetLastError = true)] private static partial nint GlobalLock(nint memory);
    [LibraryImport("kernel32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GlobalUnlock(nint memory);
    [LibraryImport("kernel32")] private static partial nuint GlobalSize(nint memory);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool PeekMessageW(out Message message, nint window, uint first, uint last, uint remove);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool TranslateMessage(ref Message message);
    [LibraryImport("user32")] private static partial nint DispatchMessageW(ref Message message);
}
