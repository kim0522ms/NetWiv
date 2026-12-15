using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Xml.Linq;
using NetWiv.Desktop;
using NetWiv.Desktop.Services;

internal static partial class WindowsExtendedTests
{
    internal static void RunPixels()
    {
        Check.Throws<ArgumentException>(() => new MessageDialogOptions { Title = "", Message = "", OkLabel = " " }.ValidateLabels());
        Check.Throws<ArgumentException>(() => new MessageDialogOptions { Title = "", Message = "", YesLabel = "Yes" }.ValidateLabels());
        Check.Throws<ArgumentException>(() => new MessageDialogOptions { Title = "", Message = "", OkLabel = "bad\0label" }.ValidateLabels());
        byte[] source = [255, 0, 128, 255, 0, 255, 42, 128, 13, 23, 33, 0, 1, 2, 3, 255];
        var image = new PixelBuffer(2, 2, source);
        source[0] = 0;
        Check.That(image.Pixels.Span[0] == 255, "PixelBuffer must own its source.");
        var dib = WindowsDibPixels.Encode(image);
        var decoded = WindowsDibPixels.Decode(dib);
        Check.That(decoded.Pixels.Span.SequenceEqual(image.Pixels.Span), "DIBV5 must preserve straight RGBA alpha and row direction.");
        Check.Throws<InvalidDataException>(() => WindowsDibPixels.Decode(dib.AsSpan(0, 125)));
        var v2 = new byte[56];
        BinaryPrimitives.WriteInt32LittleEndian(v2, 52);
        BinaryPrimitives.WriteInt32LittleEndian(v2.AsSpan(4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(v2.AsSpan(8), 1);
        BinaryPrimitives.WriteInt16LittleEndian(v2.AsSpan(12), 1);
        BinaryPrimitives.WriteInt16LittleEndian(v2.AsSpan(14), 32);
        BinaryPrimitives.WriteInt32LittleEndian(v2.AsSpan(16), 3);
        BinaryPrimitives.WriteUInt32LittleEndian(v2.AsSpan(40), 0xFF0000);
        BinaryPrimitives.WriteUInt32LittleEndian(v2.AsSpan(44), 0xFF00);
        BinaryPrimitives.WriteUInt32LittleEndian(v2.AsSpan(48), 0xFF);
        v2[52] = 1; v2[53] = 2; v2[54] = 3;
        Check.That(WindowsDibPixels.Decode(v2).Pixels.Span.SequenceEqual(new byte[] { 3, 2, 1, 255 }), "52-byte DIB header contains its own masks.");
        var bottomUp = new byte[40 + 8 * 2];
        BinaryPrimitives.WriteInt32LittleEndian(bottomUp, 40);
        BinaryPrimitives.WriteInt32LittleEndian(bottomUp.AsSpan(4), 2);
        BinaryPrimitives.WriteInt32LittleEndian(bottomUp.AsSpan(8), 2);
        BinaryPrimitives.WriteInt16LittleEndian(bottomUp.AsSpan(12), 1);
        BinaryPrimitives.WriteInt16LittleEndian(bottomUp.AsSpan(14), 24);
        bottomUp[40] = 10; bottomUp[42] = 20; bottomUp[48] = 30; bottomUp[50] = 40;
        var bottom = WindowsDibPixels.Decode(bottomUp);
        Check.That(bottom.Pixels.Span[0] == 40 && bottom.Pixels.Span[2] == 30 && bottom.Pixels.Span[8] == 20,
            "24-bit DIB must account for bottom-up rows and 4-byte padding.");
        Check.Throws<ArgumentException>(() => new PixelBuffer(2, 2, [0]));
        var xml = WindowsNotifications.BuildXml(new NotificationOptions { ApplicationId = "NetWiv.Tests", Title = "<&title>", Body = "quoted \"body\" & 🪟" });
        var texts = XDocument.Parse(xml).Descendants("text").Select(x => x.Value).ToArray();
        Check.That(texts.SequenceEqual(new[] { "<&title>", "quoted \"body\" & 🪟" }), "Toast XML must escape user content.");
    }

    internal static void RunNativePixels(WindowsDesktopServices services)
    {
        var image = new PixelBuffer(2, 2, [255, 0, 128, 255, 0, 255, 42, 128, 13, 23, 33, 0, 1, 2, 3, 255]);
        var scan = new byte[2 * 9];
        image.Pixels.Span[..8].CopyTo(scan.AsSpan(1));
        image.Pixels.Span[8..].CopyTo(scan.AsSpan(10));
        var png = Png(2, 2, 8, 6, scan);
        Check.That(services.DecodeImage(png).Pixels.Span.SequenceEqual(image.Pixels.Span), "WIC PNG decode must return RGBA straight alpha.");
        var palette = Png(2, 1, 8, 3, [0, 0, 1], [255, 0, 0, 0, 255, 0], [0, 128]);
        Check.That(services.DecodeImage(palette).Pixels.Span.SequenceEqual(new byte[] { 255, 0, 0, 0, 0, 255, 0, 128 }), "WIC palette PNG must retain palette alpha.");
        var highDepth = Png(1, 1, 16, 6, [0, 255, 255, 0, 0, 128, 0, 64, 0]);
        var highPixels = services.DecodeImage(highDepth).Pixels.Span;
        Check.That(highPixels[0] == 255 && highPixels[1] == 0 && highPixels[2] == 128 && highPixels[3] == 64, "WIC must convert 16-bit PNG channels.");
        var small = Png(1, 1, 8, 6, [0, 255, 0, 0, 255]);
        var ico = Ico(small, png);
        var fromIcon = services.DecodeImage(ico);
        Check.That(fromIcon.Width == 2 && fromIcon.Height == 2 && fromIcon.Pixels.Span.SequenceEqual(image.Pixels.Span), "ICO decoding must choose the largest frame.");
        Check.Throws<NotSupportedException>(() => services.DecodeImage([1, 2, 3]));
        Check.Throws<InvalidDataException>(() => services.DecodeImage([137, 80, 78, 71, 13, 10, 26, 10, 0]));
        var directories = services.GetDirectories("NetWiv.Synthetic.Tests");
        Check.That(Path.IsPathFullyQualified(directories.Config) && directories.Data.EndsWith(Path.Combine("NetWiv.Synthetic.Tests", "Data"), StringComparison.Ordinal), "Known folders must produce scoped absolute paths.");
        Check.Throws<ArgumentException>(() => services.GetDirectories("../escape"));
        Check.Throws<ArgumentException>(() => services.GetDirectories("CON"));
        Check.That(Path.IsPathFullyQualified(services.GetDirectory(DesktopFolder.Home))
            && services.GetDirectory(DesktopFolder.LocalData) != directories.Data, "User folders and unscoped local data must stay distinct from application data.");
        Check.That(Path.IsPathFullyQualified(services.GetDirectory(DesktopFolder.Public))
            && Path.IsPathFullyQualified(services.GetDirectory(DesktopFolder.Templates))
            && services.GetDirectory(DesktopFolder.AppLog, "NetWiv.Synthetic.Tests") == Path.Combine(Path.GetDirectoryName(directories.Data)!, "Logs"),
            "Public and templates must resolve native known folders; application logs require a scoped identity.");
        Check.Throws<ArgumentNullException>(() => services.GetDirectory(DesktopFolder.AppLog));
        Check.Throws<PlatformNotSupportedException>(() => services.GetDirectory(DesktopFolder.Executable));
        Check.Throws<PlatformNotSupportedException>(() => services.GetDirectory(DesktopFolder.Font));
        using (var prepared = WindowsNotifications.Prepare(new NotificationOptions
        { ApplicationId = "NetWiv.Synthetic.Tests", Title = "Synthetic toast ABI", Body = "Prepared only; never submitted." }))
            Check.That(prepared.Value != 0, "WinRT must create a toast from escaped synthetic XML.");
        foreach (var sound in new[] { NotificationSound.Silent, NotificationSound.Named })
            using (var prepared = WindowsNotifications.Prepare(new NotificationOptions
            { ApplicationId = "NetWiv.Synthetic.Tests", Title = "Synthetic toast sound ABI", Body = "Prepared only; never submitted.",
                Sound = sound, SoundName = sound == NotificationSound.Named ? "Notification.Mail" : null }))
                Check.That(prepared.Value != 0, "WinRT must accept explicit silent and named-system-event audio without displaying a notification.");
        Check.Throws<ArgumentException>(() => WindowsNotifications.Prepare(new NotificationOptions
        { ApplicationId = "NetWiv.Synthetic.Tests", Title = "Invalid\u0001XML", Body = "Synthetic failure." }));
        ForceCollection();
    }

    internal static void RunDialogs()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { DialogsOnSta(); }
            catch (Exception error) { failure = error; }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Check.That(thread.Join(TimeSpan.FromSeconds(20)), "Native dialog cancellation must complete within the test timeout.");
        if (failure is not null) throw new InvalidOperationException("Native dialog scenario failed.", failure);
    }

    private static void DialogsOnSta()
    {
        using var dispatcher = new ModalDispatcher();
        using var services = new WindowsDesktopServices(dispatcher);
        var directory = Directory.CreateTempSubdirectory("netwiv-dialog-test-");
        try
        {
            using (var parent = new DialogParent())
            {
                var queued = services.ShowFileDialogAsync(new FileDialogOptions { InitialDirectory = directory.FullName }, parent).AsTask();
                parent.Dispose();
                dispatcher.Until(queued);
                Check.That(queued.IsFaulted && queued.Exception!.GetBaseException() is ObjectDisposedException,
                    "A queued request must reject a parent that closed before its native turn.");
            }
            foreach (var message in new[] { false, true })
            {
                Console.WriteLine("Dialog cancellation: active parent close " + (message ? "message" : "file"));
                using var parent = new DialogParent();
                var title = "NetWiv owned parent lifetime " + Guid.NewGuid().ToString("N");
                using var automation = new DialogAutomation(title, 0, message, parent.Dispose);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                Task operation = message
                    ? services.ShowMessageDialogAsync(new MessageDialogOptions { Title = title, Message = "Owned parent lifetime fixture." }, parent, deadline.Token).AsTask()
                    : services.ShowFileDialogAsync(new FileDialogOptions { Title = title, InitialDirectory = directory.FullName }, parent, deadline.Token).AsTask();
                dispatcher.Until(operation);
                automation.ThrowIfFailed();
                Check.That(operation.IsFaulted && operation.Exception!.GetBaseException() is ObjectDisposedException && !deadline.IsCancellationRequested,
                    "Destroying the live modal parent must close its dialog and fault independently of the caller's token.");
                ForceCollection();
            }
            {
                Console.WriteLine("Dialog cancellation: owned validation prompt");
                var title = "NetWiv owned invalid folder " + Guid.NewGuid().ToString("N");
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                using var automation = new DialogAutomation(title, 1, false, onOwnedPrompt: cancellation.Cancel);
                var operation = services.ShowFileDialogAsync(new FileDialogOptions
                {
                    Kind = FileDialogKind.OpenFolders, Title = title, InitialDirectory = directory.FullName,
                    SuggestedFileName = "\"missing folder one\" \"missing folder two\""
                }, cancellationToken: cancellation.Token).AsTask();
                dispatcher.Until(operation);
                automation.ThrowIfFailed();
                Check.That(operation.IsCanceled && !deadline.IsCancellationRequested, "Cancellation must close the exact dialog's active shell validation prompt and the native file dialog.");
                ForceCollection();
            }
            AcceptedDialogs(services, dispatcher, directory.FullName);
            foreach (var kind in Enum.GetValues<FileDialogKind>())
            {
                Console.WriteLine("Dialog cancellation: " + kind);
                using var cancellation = new CancellationTokenSource();
                var title = "NetWiv cancellation " + Guid.NewGuid().ToString("N");
                using var automation = new DialogAutomation(title, 0, false, cancellation.Cancel);
                var operation = services.ShowFileDialogAsync(new FileDialogOptions
                {
                    Kind = kind, Title = title, InitialDirectory = directory.FullName,
                    SuggestedFileName = kind == FileDialogKind.SaveFile ? "synthetic.txt" : null,
                    Filters = (kind is FileDialogKind.OpenFolder or FileDialogKind.OpenFolders)
                        ? Array.Empty<FileDialogFilter>() : new[] { new FileDialogFilter("Synthetic text", new[] { "txt" }) }
                }, cancellationToken: cancellation.Token).AsTask();
                dispatcher.Until(operation);
                automation.ThrowIfFailed();
                Check.That(operation.IsCanceled, "Caller cancellation must be distinct from user dismissal for " + kind);
                ForceCollection();
            }
            using (var cancellation = new CancellationTokenSource())
            {
                Console.WriteLine("Dialog cancellation: TaskDialog");
                var title = "NetWiv message " + Guid.NewGuid().ToString("N");
                using var automation = new DialogAutomation(title, 0, true, cancellation.Cancel);
                var operation = services.ShowMessageDialogAsync(new MessageDialogOptions
                { Title = title, Message = "This owned test dialog closes automatically.", Buttons = MessageDialogButtons.OkCancel }, cancellationToken: cancellation.Token).AsTask();
                dispatcher.Until(operation);
                automation.ThrowIfFailed();
                Check.That(operation.IsCanceled, "TaskDialog must close through native cancellation while dispatch is in a modal turn.");
                ForceCollection();
            }
            Console.WriteLine("Dialog cancellation: owner shutdown");
            var shutdownTitle = "NetWiv shutdown " + Guid.NewGuid().ToString("N");
            Task? disposal = null;
            Task? repeated = null;
            using var shutdown = new DialogAutomation(shutdownTitle, 0, false, () =>
            {
                disposal = services.DisposeAsync().AsTask();
                repeated = services.DisposeAsync().AsTask();
            });
            var active = services.ShowFileDialogAsync(new FileDialogOptions { Title = shutdownTitle, InitialDirectory = directory.FullName }).AsTask();
            dispatcher.Until(active);
            shutdown.ThrowIfFailed();
            Check.That(disposal is not null && ReferenceEquals(disposal, repeated), "Concurrent disposal must share cleanup.");
            dispatcher.Until(disposal!);
            disposal!.GetAwaiter().GetResult();
            Check.That(active.IsFaulted && active.Exception!.GetBaseException() is ObjectDisposedException, "Owner shutdown must close the native dialog and terminate its task.");
        }
        finally { directory.Delete(true); }
    }

    private static void AcceptedDialogs(WindowsDesktopServices services, ModalDispatcher dispatcher, string directory)
    {
        var first = Path.Combine(directory, "first fixture.txt");
        var second = Path.Combine(directory, "second.txt");
        File.WriteAllText(first, "synthetic first fixture");
        File.WriteAllText(second, "synthetic second fixture");
        var firstFolder = Directory.CreateDirectory(Path.Combine(directory, "first folder")).FullName;
        var secondFolder = Directory.CreateDirectory(Path.Combine(directory, "second folder")).FullName;
        foreach (var kind in Enum.GetValues<FileDialogKind>())
        {
            Console.WriteLine("Dialog acceptance: " + kind);
            var title = "NetWiv owned dialog " + Guid.NewGuid().ToString("N");
            using var automation = new DialogAutomation(title, 1, false, selectAllFolders: kind == FileDialogKind.OpenFolders);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var operation = services.ShowFileDialogAsync(new FileDialogOptions
            {
                Kind = kind, Title = title, InitialDirectory = directory,
                SuggestedFileName = kind switch
                {
                    FileDialogKind.OpenFile => Path.GetFileName(first),
                    FileDialogKind.OpenFiles => "\"" + Path.GetFileName(first) + "\" \"" + Path.GetFileName(second) + "\"",
                    FileDialogKind.SaveFile => "new output.txt", _ => null
                },
                Filters = (kind is FileDialogKind.OpenFolder or FileDialogKind.OpenFolders)
                    ? Array.Empty<FileDialogFilter>() : new[] { new FileDialogFilter("Synthetic text", new[] { "txt" }) }
            }, cancellationToken: deadline.Token).AsTask();
            dispatcher.Until(operation);
            automation.ThrowIfFailed();
            Check.That(operation.IsCompletedSuccessfully, "Owned dialog acceptance must complete before its cancellation deadline.");
            var result = operation.GetAwaiter().GetResult();
            string[] expected = kind switch
            {
                FileDialogKind.OpenFile => [first], FileDialogKind.OpenFiles => [first, second],
                FileDialogKind.OpenFolder => [directory], FileDialogKind.OpenFolders => [firstFolder, secondFolder],
                _ => [Path.Combine(directory, "new output.txt")]
            };
            Check.That(result.Outcome == DialogOutcome.Accepted && new HashSet<string>(result.Paths, StringComparer.OrdinalIgnoreCase).SetEquals(expected),
                "Accepted shell paths must match only the owned synthetic fixture selection.");
            if (kind == FileDialogKind.SaveFile) Check.That(!File.Exists(expected[0]), "Selecting a save path must not itself write a file.");
            ForceCollection();
        }
        var messageCases = new[]
        {
            (MessageDialogButtons.Ok, 1, MessageDialogResult.Ok),
            (MessageDialogButtons.YesNo, 6, MessageDialogResult.Yes),
            (MessageDialogButtons.YesNo, 7, MessageDialogResult.No),
            (MessageDialogButtons.OkCancel, 2, MessageDialogResult.Cancel),
            (MessageDialogButtons.YesNoCancel, 2, MessageDialogResult.Cancel)
        };
        foreach (var (buttons, nativeButton, expected) in messageCases)
        {
            Console.WriteLine("Dialog acceptance: TaskDialog " + expected);
            var title = "NetWiv owned alert " + Guid.NewGuid().ToString("N");
            using var automation = new DialogAutomation(title, nativeButton, true);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var operation = services.ShowMessageDialogAsync(new MessageDialogOptions
            {
                Title = title, Message = "Owned synthetic message fixture.", Buttons = buttons,
                OkLabel = buttons is MessageDialogButtons.Ok or MessageDialogButtons.OkCancel ? "Proceed <&>" : null,
                CancelLabel = buttons is MessageDialogButtons.OkCancel or MessageDialogButtons.YesNoCancel ? "Dismiss fixture" : null,
                YesLabel = buttons is MessageDialogButtons.YesNo or MessageDialogButtons.YesNoCancel ? "Accept fixture" : null,
                NoLabel = buttons is MessageDialogButtons.YesNo or MessageDialogButtons.YesNoCancel ? "Decline fixture" : null
            }, cancellationToken: deadline.Token).AsTask();
            dispatcher.Until(operation);
            automation.ThrowIfFailed();
            Check.That(operation.IsCompletedSuccessfully && operation.GetAwaiter().GetResult() == expected,
                "Native TaskDialog buttons must map to their typed results without caller cancellation.");
            ForceCollection();
        }
        {
            var title = "NetWiv owned dismissed dialog " + Guid.NewGuid().ToString("N");
            using var automation = new DialogAutomation(title, 2, false);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var operation = services.ShowFileDialogAsync(new FileDialogOptions { Title = title, InitialDirectory = directory }, cancellationToken: deadline.Token).AsTask();
            dispatcher.Until(operation);
            automation.ThrowIfFailed();
            Check.That(operation.IsCompletedSuccessfully && operation.GetAwaiter().GetResult().Outcome == DialogOutcome.CancelledByUser,
                "Owned native Cancel must return user dismissal, distinct from a cancelled caller token.");
        }
    }

    private sealed class DialogParent : INativeWindowHandle, IDisposable
    {
        public nint Handle { get; private set; } = CreateWindowExW(0, "STATIC", "NetWiv synthetic parent", 0, 0, 0, 100, 100, 0, 0, 0, 0);
        public string Platform => "windows";
        public void Dispose() { var value = Handle; Handle = 0; if (value != 0) DestroyWindow(value); }
    }
    [LibraryImport("user32", StringMarshalling = StringMarshalling.Utf16)] private static partial nint CreateWindowExW(uint ex, string @class, string title, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint data);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DestroyWindow(nint window);

    private static void ForceCollection()
    {
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
    }

    private sealed class ModalDispatcher : IUiDispatcher, IDisposable
    {
        private readonly int owner = Environment.CurrentManagedThreadId;
        private readonly ConcurrentQueue<Action> queue = new();
        public bool CheckAccess() => owner == Environment.CurrentManagedThreadId;
        private readonly AutoResetEvent posted = new(false);
        public void Dispose() => posted.Dispose();
        public void Post(Action action) { queue.Enqueue(action); posted.Set(); }
        public ValueTask<T> InvokeAsync<T>(Func<T> action, CancellationToken beforeAdmission = default)
        {
            beforeAdmission.ThrowIfCancellationRequested();
            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            Post(() => { try { completion.TrySetResult(action()); } catch (Exception error) { completion.TrySetException(error); } });
            return new ValueTask<T>(completion.Task);
        }
        internal void Until(Task task)
        {
            WaitHandle[] signals = [posted, ((IAsyncResult)task).AsyncWaitHandle];
            while (!task.IsCompleted)
            {
                if (queue.TryDequeue(out var action)) action();
                else if (WaitHandle.WaitAny(signals, TimeSpan.FromSeconds(30)) == WaitHandle.WaitTimeout)
                    throw new TimeoutException("Native modal operation did not signal completion.");
            }
        }
    }

    private static byte[] Png(int width, int height, byte depth, byte color, byte[] scanlines, byte[]? palette = null, byte[]? alpha = null)
    {
        using var result = new MemoryStream();
        result.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width); BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = depth; header[9] = color;
        Chunk(result, "IHDR", header);
        if (palette is not null) Chunk(result, "PLTE", palette);
        if (alpha is not null) Chunk(result, "tRNS", alpha);
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.SmallestSize, true)) zlib.Write(scanlines);
        Chunk(result, "IDAT", compressed.ToArray()); Chunk(result, "IEND", []);
        return result.ToArray();
    }
    private static void Chunk(Stream target, string kind, byte[] bytes)
    {
        Span<byte> length = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length); target.Write(length);
        var type = System.Text.Encoding.ASCII.GetBytes(kind); target.Write(type); target.Write(bytes);
        uint crc = 0xFFFFFFFF;
        foreach (var b in type.Concat(bytes)) { crc ^= b; for (var bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xEDB88320u : 0); }
        BinaryPrimitives.WriteUInt32BigEndian(length, ~crc); target.Write(length);
    }
    private static byte[] Ico(byte[] small, byte[] large)
    {
        var bytes = new byte[38 + small.Length + large.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(2), 1); BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(4), 2);
        var position = 38;
        for (var index = 0; index < 2; index++)
        {
            var png = index == 0 ? small : large;
            var entry = bytes.AsSpan(6 + index * 16, 16); entry[0] = entry[1] = (byte)(index + 1);
            BinaryPrimitives.WriteUInt16LittleEndian(entry[4..], 1); BinaryPrimitives.WriteUInt16LittleEndian(entry[6..], 32);
            BinaryPrimitives.WriteInt32LittleEndian(entry[8..], png.Length); BinaryPrimitives.WriteInt32LittleEndian(entry[12..], position);
            png.CopyTo(bytes, position); position += png.Length;
        }
        return bytes;
    }
}
