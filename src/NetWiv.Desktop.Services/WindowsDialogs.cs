using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace NetWiv.Desktop.Services;

public sealed unsafe partial class WindowsDesktopServices
{
    private WindowsDialogManager? dialogs;
    private readonly object dialogGate = new();
    private Task? disposalCompletion;
    private void ShowMenuAbout(AboutMetadata? metadata, INativeWindowHandle parent, Func<bool> admitted, MenuSnapshot snapshot, long id)
    {
        var reference = Menus.RetainAbout(snapshot, id);
        try { _ = WindowsDialogManager.ObserveAbout(Dialogs.ShowAbout(metadata ?? new AboutMetadata(), parent, admitted, reference: reference), Menus); }
        catch { reference.Dispose(); throw; }
    }
    public ValueTask<FileDialogResult> ShowFileDialogAsync(FileDialogOptions options, INativeWindowHandle? parent = null,
        CancellationToken cancellationToken = default) => Dialogs.ShowFile(options, parent, cancellationToken);
    public ValueTask<MessageDialogResult> ShowMessageDialogAsync(MessageDialogOptions options, INativeWindowHandle? parent = null,
        CancellationToken cancellationToken = default) => Dialogs.ShowMessage(options, parent, cancellationToken);
    private WindowsDialogManager Dialogs
    {
        get
        {
            lock (dialogGate)
            {
                if (disposed || Volatile.Read(ref serviceStopping) != 0) throw new ObjectDisposedException(nameof(WindowsDesktopServices));
                return dialogs ??= new WindowsDialogManager(dispatcher, window);
            }
        }
    }
    public ValueTask DisposeAsync()
    {
        WindowsDialogManager? manager;
        TaskCompletionSource<bool> completion;
        lock (dialogGate)
        {
            if (disposalCompletion is not null) return new ValueTask(disposalCompletion);
            if (disposed) return ValueTask.CompletedTask;
            Interlocked.Exchange(ref serviceStopping, 1);
            manager = dialogs;
            completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            disposalCompletion = completion.Task;
        }
        var nativeWindow = Volatile.Read(ref window);
        if (nativeWindow != 0) PostMessageW(nativeWindow, TrayCancelMessage, brokerIdentity, 0); // The broker validates identity before ending its menu.
        _ = WindowsDialogManager.CompleteDisposalAsync(this, dispatcher, manager, completion);
        return new ValueTask(completion.Task);
    }
}

internal sealed partial class WindowsDialogManager(IUiDispatcher dispatcher, nint messageWindow)
{
    internal static async Task ObserveAbout(ValueTask<MessageDialogResult> operation, DesktopMenus menus)
    {
        try { await operation.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception error) { menus.ReportActionFailure(error); }
    }
    internal const uint CancelMessage = 0x8000 + 0x316;
    private static long nextRequest;
    private static readonly ConcurrentDictionary<long, Request> Requests = new();
    private readonly ConcurrentDictionary<long, Request> owned = new();
    private int stopping;
    private readonly nint nativeWindow = messageWindow;
    private readonly IUiDispatcher ui = dispatcher;
    internal bool Active => owned.Values.Any(r => r.Running);

    internal ValueTask<FileDialogResult> ShowFile(FileDialogOptions options, INativeWindowHandle? parent, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!Enum.IsDefined(options.Kind)) throw new ArgumentOutOfRangeException(nameof(options));
        return Admit(new FileRequest(this, Next(), options, Parent(parent)), token);
    }
    internal ValueTask<MessageDialogResult> ShowMessage(MessageDialogOptions options, INativeWindowHandle? parent, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Title);
        ArgumentNullException.ThrowIfNull(options.Message);
        if (!Enum.IsDefined(options.Buttons) || !Enum.IsDefined(options.Icon)) throw new ArgumentOutOfRangeException(nameof(options));
        options.ValidateLabels();
        return Admit(new MessageRequest(this, Next(), options, Parent(parent)), token);
    }
    internal ValueTask<MessageDialogResult> ShowAbout(AboutMetadata metadata, INativeWindowHandle parent, Func<bool>? admitted = null,
        CancellationToken token = default, IDisposable? reference = null)
    {
        metadata.Validate();
        var options = new MessageDialogOptions { Title = metadata.Name is { } name ? "About " + name : "About", Message = metadata.PlainText() };
        var request = new MessageRequest(this, Next(), options, Parent(parent), metadata.Icon, admitted) { UiCleanup = reference is null ? null : reference.Dispose };
        return Admit(request, token);
    }
    private static long Next() => Interlocked.Increment(ref nextRequest);
    private static DialogParent Parent(INativeWindowHandle? parent)
    {
        if (parent is null) return new(null, 0);
        if (parent.Platform != "windows" || parent.Handle == 0) throw new ArgumentException("Dialog parent must be a live Windows window.", nameof(parent));
        return new(parent, parent.Handle);
    }
    private sealed record DialogParent(INativeWindowHandle? Owner, nint Captured)
    {
        internal unsafe nint Validate()
        {
            if (Owner is null) return 0;
            if (Owner.Handle == 0 || Owner.Handle != Captured) throw new ObjectDisposedException("Dialog parent");
            if (GetWindowThreadProcessId(Captured, null) != GetCurrentThreadId())
                throw new InvalidOperationException("Dialog parent must be a live window owned by the current UI thread.");
            return Captured;
        }
    }
    private ValueTask<T> Admit<T>(Request<T> request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref stopping) != 0, this);
        request.Token = token;
        Requests[request.Id] = request;
        owned[request.Id] = request;
        request.Cancellation = token.Register(static state => ((Request)state!).RequestCancel(false), request);
        if (request.Finished) request.Cancellation.Dispose();
        if (Volatile.Read(ref stopping) != 0) request.RequestCancel(true);
        try
        {
            var admission = ui.InvokeAsync(() => { request.Execute(); return true; }, token);
            _ = ObserveAdmission(admission, request);
        }
        catch { request.Finish(); throw; }
        return new ValueTask<T>(request.Completion.Task);
    }
    private static async Task ObserveAdmission<T>(ValueTask<bool> admission, Request<T> request)
    {
        try { await admission.ConfigureAwait(false); }
        catch (Exception error) { request.AdmissionFailed(error); request.Finish(); }
    }
    internal static void Cancel(nuint requestId)
    {
        if (Requests.TryGetValue((long)requestId, out var request))
        {
            request.CancelNative();
            request.StartCancellationTimer();
        }
    }
    internal static bool RetryCancel(nint window, nuint requestId)
    {
        if (!Requests.TryGetValue((long)requestId, out var request) || request.MessageWindow != window) return false;
        request.CancelNative();
        return true;
    }
    internal void Stop()
    {
        Interlocked.Exchange(ref stopping, 1);
        foreach (var request in owned.Values) request.RequestCancel(true);
    }
    internal static async ValueTask DisposeOwnerAsync(WindowsDesktopServices owner, IUiDispatcher dispatcher, WindowsDialogManager? manager)
    {
        manager?.Stop(); // Posts native cancellation, which runs even while the dispatcher suppresses nested drains.
        var pending = manager?.owned.Values.Select(request => request.Cleanup).ToArray() ?? [];
        var cleanup = dispatcher.InvokeSystemAsync(() => { owner.Dispose(); return true; });
        await cleanup.ConfigureAwait(false);
        await Task.WhenAll(pending).ConfigureAwait(false);
    }
    internal static async Task CompleteDisposalAsync(WindowsDesktopServices owner, IUiDispatcher dispatcher,
        WindowsDialogManager? manager, TaskCompletionSource<bool> completion)
    {
        try { await DisposeOwnerAsync(owner, dispatcher, manager).ConfigureAwait(false); completion.TrySetResult(true); }
        catch (Exception error) { completion.TrySetException(error); }
    }

    private abstract class Request(WindowsDialogManager owner, long id)
    {
        internal long Id { get; } = id;
        internal CancellationToken Token;
        internal CancellationTokenRegistration Cancellation;
        private int lifecycle;
        private int cleanupDone;
        private int cleanupScheduled;
        private readonly TaskCompletionSource<bool> cleanupCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Cleanup => cleanupCompletion.Task;
        internal Action? UiCleanup;
        internal bool Running => Volatile.Read(ref lifecycle) == 1;
        internal bool Finished => Volatile.Read(ref lifecycle) == 2;
        internal int Cancelled;
        internal bool OwnerStopping;
        internal bool ParentClosed;
        private nint parentWindow;
        private bool cancellationTimer;
        internal nint MessageWindow => owner.nativeWindow;
        internal void RequestCancel(bool stopping)
        {
            if (stopping) OwnerStopping = true;
            Interlocked.Exchange(ref Cancelled, 1);
            if (Interlocked.CompareExchange(ref lifecycle, 2, 0) == 0)
            {
                CompleteCancellation();
                Finish();
                return;
            }
            if (Finished) return;
            if (!PostMessageW(owner.nativeWindow, CancelMessage, (nuint)Id, 0))
                CancelPostFailed(new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(), "Dialog cancellation could not reach its owner thread."));
        }
        internal abstract void CancelPostFailed(Exception error);
        internal abstract void CompleteCancellation();
        internal abstract void CancelNative();
        protected unsafe void WatchParent(DialogParent parent)
        {
            var window = parent.Validate();
            if (window == 0) return;
            if (!SetWindowSubclass(window, &ParentProcedure, (nuint)Id, 0))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
            parentWindow = window;
        }
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static unsafe nint ParentProcedure(nint window, uint message, nuint wParam, nint lParam, nuint id, nuint data)
        {
            try
            {
                using var scope = UiExecutionContext.Suppress();
                if (message == 0x82)
                {
                    RemoveWindowSubclass(window, &ParentProcedure, id);
                    if (Requests.TryGetValue((long)id, out var request))
                    {
                        request.parentWindow = 0;
                        request.ParentClosed = true;
                        request.RequestCancel(false);
                    }
                }
            }
            catch { /* Managed failures must not cross the native parent callback. */ }
            return DefSubclassProc(window, message, wParam, lParam);
        }
        internal void StartCancellationTimer()
        {
            if (!Running || cancellationTimer) return;
            // Shell initialization can acknowledge Close before its modal HWND is ready.
            // Retry asynchronously in the native modal loop until Show actually returns.
            if (SetTimer(owner.nativeWindow, (nuint)Id, 50, 0) == 0)
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(), "Dialog cancellation timer could not be scheduled.");
            cancellationTimer = true;
        }
        internal abstract void Execute();
        internal unsafe void Finish()
        {
            Interlocked.Exchange(ref lifecycle, 2);
            if (UiCleanup is not null && !owner.ui.CheckAccess())
            {
                if (Interlocked.Exchange(ref cleanupScheduled, 1) == 0)
                    try { owner.ui.PostSystem(Finish); } catch (Exception error) { cleanupCompletion.TrySetException(error); }
                return;
            }
            if (Interlocked.Exchange(ref cleanupDone, 1) != 0) return;
            try
            {
                if (cancellationTimer) { KillTimer(owner.nativeWindow, (nuint)Id); cancellationTimer = false; }
                if (parentWindow != 0) { RemoveWindowSubclass(parentWindow, &ParentProcedure, (nuint)Id); parentWindow = 0; }
                Cancellation.Dispose();
                UiCleanup?.Invoke(); UiCleanup = null;
                cleanupCompletion.TrySetResult(true);
            }
            catch (Exception error) { cleanupCompletion.TrySetException(error); }
            finally { Requests.TryRemove(Id, out _); owner.owned.TryRemove(Id, out _); }
        }
        protected bool TryStart() => Interlocked.CompareExchange(ref lifecycle, 1, 0) == 0;
    }

    private abstract class Request<T>(WindowsDialogManager owner, long id) : Request(owner, id)
    {
        internal TaskCompletionSource<T> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal override void CancelPostFailed(Exception error)
        {
            // Never release a running native dialog because a wake failed. Execute still owns cleanup.
            if (!Running) Completion.TrySetException(error);
        }
        protected abstract T Run();
        protected abstract bool UserCancelled(T result);
        internal override void Execute()
        {
            if (!TryStart()) return;
            var initialized = false;
            try
            {
                if (Cancelled != 0) { CompleteCancellation(); return; }
                var hr = CoInitializeEx(0, 2 | 4);
                Marshal.ThrowExceptionForHR(hr);
                initialized = true;
                var result = Run();
                if (ParentClosed || UserCancelled(result) && Cancelled != 0) CompleteCancellation();
                else Completion.TrySetResult(result);
            }
            catch (Exception error) { if (ParentClosed) CompleteCancellation(); else Completion.TrySetException(error); }
            finally { Finish(); if (initialized) CoUninitialize(); }
        }
        internal void AdmissionFailed(Exception error)
        {
            if (error is OperationCanceledException) Completion.TrySetCanceled(Token);
            else Completion.TrySetException(error);
        }
        internal override void CompleteCancellation()
        {
            if (ParentClosed) Completion.TrySetException(new ObjectDisposedException("Dialog parent"));
            else if (OwnerStopping) Completion.TrySetException(new ObjectDisposedException(nameof(WindowsDesktopServices)));
            else Completion.TrySetCanceled(Token);
        }
    }

    private sealed class FileRequest(WindowsDialogManager owner, long id, FileDialogOptions options, DialogParent parent)
        : Request<FileDialogResult>(owner, id)
    {
        private IFileDialog? dialog;
        private bool cancelling;
        internal override void CancelNative()
        {
            if (!Running || dialog is null || cancelling) return;
            cancelling = true;
            try
            {
                if (((IOleWindow)dialog).GetWindow(out var ownerWindow) >= 0 && ownerWindow != 0)
                    CloseOwnedPrompts(ownerWindow);
                dialog.Close(unchecked((int)0x800704C7));
                // Some shell initialization paths acknowledge Close without ending Show.
                // Close only this COM dialog's current native window, on its owning thread.
                if (((IOleWindow)dialog).GetWindow(out var nativeWindow) >= 0 && nativeWindow != 0)
                    SendMessageW(nativeWindow, 0x10, 0, 0);
            }
            finally { cancelling = false; }
        }
        private static unsafe void CloseOwnedPrompts(nint root)
        {
            // A shell validation prompt can disable the main dialog and block Close.
            // Follow only this retained dialog's active popup chain, never a desktop enumeration.
            char* name = stackalloc char[32];
            for (var attempt = 0; attempt < 16; attempt++)
            {
                var popup = GetLastActivePopup(root);
                if (popup == 0 || popup == root || GetWindowThreadProcessId(popup, null) != GetCurrentThreadId()) return;
                var owner = GetWindow(popup, 4); // GW_OWNER
                var depth = 0;
                while (owner != 0 && owner != root && depth++ < 16) owner = GetWindow(owner, 4);
                if (owner != root) return;
                var length = GetClassNameW(popup, name, 32);
                if (!new ReadOnlySpan<char>(name, length).SequenceEqual("#32770".AsSpan())) return;
                SendMessageW(popup, 0x10, 0, 0);
            }
        }
        protected override bool UserCancelled(FileDialogResult result) => result.Outcome == DialogOutcome.CancelledByUser;
        protected override FileDialogResult Run()
        {
            WatchParent(parent);
            var clsid = new Guid(options.Kind == FileDialogKind.SaveFile ? "C0B4E2F3-BA21-4773-8DBA-335EC946EB8B" : "DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7");
            var iid = new Guid("42F85136-DB7E-439C-85F1-E4075D135FC8");
            Marshal.ThrowExceptionForHR(CoCreateInstance(in clsid, 0, 1, in iid, out dialog));
            uint eventCookie = 0;
            var advised = false;
            var events = new FileDialogEvents(() => { if (Cancelled != 0) CancelNative(); });
            try
            {
                Marshal.ThrowExceptionForHR(dialog!.Advise(events, out eventCookie));
                advised = true;
                Marshal.ThrowExceptionForHR(dialog!.GetOptions(out var flags));
                flags |= 0x40 | 0x02000000 | 8; // Filesystem, no recent-document entry, preserve process working directory.
                if (options.Kind is FileDialogKind.OpenFolder or FileDialogKind.OpenFolders) flags |= 0x20;
                if (options.Kind is FileDialogKind.OpenFiles or FileDialogKind.OpenFolders) flags |= 0x200;
                Marshal.ThrowExceptionForHR(dialog.SetOptions(flags));
                if (options.Title is { } title) Marshal.ThrowExceptionForHR(dialog.SetTitle(title));
                if (options.SuggestedFileName is { } name) Marshal.ThrowExceptionForHR(dialog.SetFileName(name));
                if (options.InitialDirectory is { } directory)
                {
                    var itemId = new Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE");
                    Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(directory, 0, in itemId, out var folder));
                    try { Marshal.ThrowExceptionForHR(dialog.SetFolder(folder)); }
                    finally { Release(folder); }
                }
                SetFilters(dialog, options.Filters);
                if (Cancelled != 0) return new(DialogOutcome.CancelledByUser, []);
                var hr = dialog.Show(parent.Validate());
                if (hr == unchecked((int)0x800704C7)) return new(DialogOutcome.CancelledByUser, []);
                Marshal.ThrowExceptionForHR(hr);
                var paths = new List<string>();
                if (options.Kind is FileDialogKind.OpenFiles or FileDialogKind.OpenFolders)
                {
                    var open = (IFileOpenDialog)dialog;
                    Marshal.ThrowExceptionForHR(open.GetResults(out var items));
                    try
                    {
                        Marshal.ThrowExceptionForHR(items.GetCount(out var count));
                        for (uint i = 0; i < count; i++)
                        {
                            Marshal.ThrowExceptionForHR(items.GetItemAt(i, out var item));
                            try { paths.Add(PathOf(item)); } finally { Release(item); }
                        }
                    }
                    finally { Release(items); }
                }
                else
                {
                    Marshal.ThrowExceptionForHR(dialog.GetResult(out var item));
                    try { paths.Add(PathOf(item)); } finally { Release(item); }
                }
                return new(DialogOutcome.Accepted, paths.AsReadOnly());
            }
            finally
            {
                if (advised) dialog!.Unadvise(eventCookie);
                GC.KeepAlive(events);
                Release(dialog); dialog = null;
            }
        }
        private static string PathOf(IShellItem item)
        {
            Marshal.ThrowExceptionForHR(item.GetDisplayName(0x80058000, out var path));
            try { return Marshal.PtrToStringUni(path) ?? throw new InvalidDataException("The shell returned an empty path."); }
            finally { Marshal.FreeCoTaskMem(path); }
        }
        private static unsafe void SetFilters(IFileDialog dialog, IReadOnlyList<FileDialogFilter> filters)
        {
            if (filters.Count == 0) return;
            var native = new FilterSpec[filters.Count];
            try
            {
                for (var i = 0; i < filters.Count; i++)
                {
                    var filter = filters[i];
                    if (string.IsNullOrWhiteSpace(filter.Name) || filter.Extensions.Count == 0)
                        throw new ArgumentException("Each dialog filter needs a name and extension.");
                    foreach (var extension in filter.Extensions)
                        if (string.IsNullOrWhiteSpace(extension) || extension.IndexOfAny([';', '/', '\\', '\0']) >= 0)
                            throw new ArgumentException("Invalid dialog filter extension.");
                    native[i].Name = Marshal.StringToCoTaskMemUni(filter.Name);
                    native[i].Spec = Marshal.StringToCoTaskMemUni(string.Join(';', filter.Extensions.Select(e => e == "*" ? "*.*" : "*." + e.TrimStart('.'))));
                }
                fixed (FilterSpec* data = native) Marshal.ThrowExceptionForHR(dialog.SetFileTypes((uint)native.Length, (nint)data));
            }
            finally { foreach (var filter in native) { Marshal.FreeCoTaskMem(filter.Name); Marshal.FreeCoTaskMem(filter.Spec); } }
        }
    }

    private sealed class MessageRequest(WindowsDialogManager owner, long id, MessageDialogOptions options, DialogParent parent,
        PixelBuffer? icon = null, Func<bool>? admitted = null)
        : Request<MessageDialogResult>(owner, id)
    {
        private nint dialogWindow;
        internal override void CancelNative() { if (dialogWindow != 0) SendMessageW(dialogWindow, 0x400 + 102, 2, 0); }
        protected override bool UserCancelled(MessageDialogResult result) => result == MessageDialogResult.Cancel;
        protected override unsafe MessageDialogResult Run()
        {
            if (admitted is not null && !admitted()) throw new OperationCanceledException("The menu action was revoked before dialog admission.");
            WatchParent(parent);
            var title = Marshal.StringToCoTaskMemUni(options.Title);
            var content = Marshal.StringToCoTaskMemUni(options.Message);
            var labels = new List<nint>();
            nint nativeIcon = 0;
            try
            {
                if (icon is not null) nativeIcon = WindowsImages.CreateIcon(icon);
                uint buttons = options.Buttons switch { MessageDialogButtons.Ok => 1, MessageDialogButtons.OkCancel => 1 | 8, MessageDialogButtons.YesNo => 2 | 4, _ => 2 | 4 | 8 };
                TaskDialogButton* custom = stackalloc TaskDialogButton[4];
                uint count = 0;
                Add(options.OkLabel, 1, 1);
                Add(options.YesLabel, 6, 2);
                Add(options.NoLabel, 7, 4);
                Add(options.CancelLabel, 2, 8);
                var config = new TaskDialogConfig
                {
                    Size = (uint)sizeof(TaskDialogConfig), Parent = parent.Validate(), Flags = 8u | 0x1000000u | (nativeIcon != 0 ? 2u : 0u),
                    CommonButtons = buttons, Title = title, Content = content, Callback = &TaskCallback, Data = (nint)Id,
                    ButtonCount = count, Buttons = (nint)custom,
                    DefaultButton = options.Buttons is MessageDialogButtons.Ok or MessageDialogButtons.OkCancel ? 1 : 6,
                    MainIcon = nativeIcon != 0 ? nativeIcon : options.Icon switch { MessageDialogIcon.Warning => (nint)0xFFFF, MessageDialogIcon.Error => (nint)0xFFFE, MessageDialogIcon.Information => (nint)0xFFFD, _ => 0 }
                };
                Marshal.ThrowExceptionForHR(TaskDialogIndirect(ref config, out var button, 0, 0));
                return button switch { 1 => MessageDialogResult.Ok, 6 => MessageDialogResult.Yes, 7 => MessageDialogResult.No, _ => MessageDialogResult.Cancel };
                void Add(string? label, int id, uint flag)
                {
                    if (label is null) return;
                    var text = Marshal.StringToCoTaskMemUni(label);
                    labels.Add(text);
                    custom[count++] = new TaskDialogButton { Id = id, Text = text };
                    buttons &= ~flag;
                }
            }
            finally { dialogWindow = 0; if (nativeIcon != 0) DestroyIcon(nativeIcon); foreach (var label in labels) Marshal.FreeCoTaskMem(label); Marshal.FreeCoTaskMem(title); Marshal.FreeCoTaskMem(content); }
        }
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int TaskCallback(nint window, uint notification, nuint wParam, nint lParam, nint data)
        {
            try
            {
                if (Requests.TryGetValue((long)data, out var value) && value is MessageRequest request && notification == 0)
                {
                    request.dialogWindow = window;
                    if (request.Cancelled != 0) request.CancelNative();
                }
            }
            catch { return unchecked((int)0x80004005); }
            return 0;
        }
    }

    private static void Release(object? value) => WindowsComOwnership.Release(value);
    [StructLayout(LayoutKind.Sequential)] private struct FilterSpec { public nint Name; public nint Spec; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)] private struct TaskDialogButton { public int Id; public nint Text; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)] private unsafe struct TaskDialogConfig
    {
        public uint Size; public nint Parent; public nint Instance; public uint Flags; public uint CommonButtons; public nint Title;
        public nint MainIcon; public nint MainInstruction; public nint Content; public uint ButtonCount; public nint Buttons;
        public int DefaultButton; public uint RadioCount; public nint Radios; public int DefaultRadio; public nint Verification;
        public nint Expanded; public nint ExpandedControl; public nint CollapsedControl; public nint FooterIcon; public nint Footer;
        public delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nint, int> Callback; public nint Data; public uint Width;
    }
    [LibraryImport("user32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool PostMessageW(nint window, uint message, nuint wParam, nint lParam);
    [LibraryImport("user32")] private static partial nint SendMessageW(nint window, uint message, nuint wParam, nint lParam);
    [LibraryImport("user32")] private static partial nint GetLastActivePopup(nint window);
    [LibraryImport("user32")] private static partial nint GetWindow(nint window, uint command);
    [LibraryImport("user32")] private static unsafe partial int GetClassNameW(nint window, char* name, int capacity);
    [LibraryImport("comctl32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static unsafe partial bool SetWindowSubclass(nint window, delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nuint, nuint, nint> callback, nuint id, nuint data);
    [LibraryImport("comctl32")] [return: MarshalAs(UnmanagedType.Bool)] private static unsafe partial bool RemoveWindowSubclass(nint window, delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nuint, nuint, nint> callback, nuint id);
    [LibraryImport("comctl32")] private static partial nint DefSubclassProc(nint window, uint message, nuint wParam, nint lParam);
    [LibraryImport("user32")] private static unsafe partial uint GetWindowThreadProcessId(nint window, uint* process);
    [LibraryImport("kernel32")] private static partial uint GetCurrentThreadId();
    [LibraryImport("user32", SetLastError = true)] private static partial nuint SetTimer(nint window, nuint id, uint interval, nint callback);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool KillTimer(nint window, nuint id);
    [LibraryImport("ole32")] private static partial int CoInitializeEx(nint reserved, uint flags);
    [LibraryImport("ole32")] private static partial void CoUninitialize();
    [LibraryImport("ole32")] private static partial int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid,
        [MarshalUsing(typeof(UniqueComInterfaceMarshaller<IFileDialog>))] out IFileDialog dialog);
    [LibraryImport("shell32", StringMarshalling = StringMarshalling.Utf16)] private static partial int SHCreateItemFromParsingName(string path, nint context, in Guid iid,
        [MarshalUsing(typeof(UniqueComInterfaceMarshaller<IShellItem>))] out IShellItem item);
    [LibraryImport("comctl32")] private static partial int TaskDialogIndirect(ref TaskDialogConfig config, out int button, nint radio, nint verified);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DestroyIcon(nint icon);
}

[GeneratedComInterface, Guid("42F85136-DB7E-439C-85F1-E4075D135FC8")]
internal partial interface IFileDialog
{
    [PreserveSig] int Show(nint owner);
    [PreserveSig] int SetFileTypes(uint count, nint filters);
    [PreserveSig] int SetFileTypeIndex(uint index);
    [PreserveSig] int GetFileTypeIndex(out uint index);
    [PreserveSig] int Advise(IFileDialogEvents events, out uint cookie);
    [PreserveSig] int Unadvise(uint cookie);
    [PreserveSig] int SetOptions(uint options);
    [PreserveSig] int GetOptions(out uint options);
    [PreserveSig] int SetDefaultFolder(IShellItem item);
    [PreserveSig] int SetFolder(IShellItem item);
    [PreserveSig] int GetFolder(out nint item);
    [PreserveSig] int GetCurrentSelection(out nint item);
    [PreserveSig] int SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
    [PreserveSig] int GetFileName(out nint name);
    [PreserveSig] int SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
    [PreserveSig] int SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string text);
    [PreserveSig] int SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string text);
    [PreserveSig] int GetResult([MarshalUsing(typeof(UniqueComInterfaceMarshaller<IShellItem>))] out IShellItem item);
    [PreserveSig] int AddPlace(IShellItem item, int placement);
    [PreserveSig] int SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string extension);
    [PreserveSig] int Close(int result);
    [PreserveSig] int SetClientGuid(in Guid guid);
    [PreserveSig] int ClearClientData();
    [PreserveSig] int SetFilter(nint filter);
}
[GeneratedComInterface, Guid("D57C7288-D4AD-4768-BE02-9D969532D960")]
internal partial interface IFileOpenDialog : IFileDialog
{
    [PreserveSig] int GetResults([MarshalUsing(typeof(UniqueComInterfaceMarshaller<IShellItemArray>))] out IShellItemArray items);
    [PreserveSig] int GetSelectedItems(out nint items);
}
[GeneratedComInterface, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE")]
internal partial interface IShellItem
{
    [PreserveSig] int BindToHandler(nint context, in Guid handler, in Guid iid, out nint result);
    [PreserveSig] int GetParent(out nint parent);
    [PreserveSig] int GetDisplayName(uint kind, out nint name);
    [PreserveSig] int GetAttributes(uint mask, out uint attributes);
    [PreserveSig] int Compare(IShellItem other, uint hint, out int order);
}
[GeneratedComInterface, Guid("B63EA76D-1F85-456F-A19C-48159EFA858B")]
internal partial interface IShellItemArray
{
    [PreserveSig] int BindToHandler(nint context, in Guid handler, in Guid iid, out nint result);
    [PreserveSig] int GetPropertyStore(uint flags, in Guid iid, out nint store);
    [PreserveSig] int GetPropertyDescriptionList(nint key, in Guid iid, out nint list);
    [PreserveSig] int GetAttributes(uint flags, uint mask, out uint attributes);
    [PreserveSig] int GetCount(out uint count);
    [PreserveSig] int GetItemAt(uint index, [MarshalUsing(typeof(UniqueComInterfaceMarshaller<IShellItem>))] out IShellItem item);
    [PreserveSig] int EnumItems(out nint enumerator);
}

[GeneratedComInterface, Guid("973510DB-7D7F-452B-8975-74A85828D354")]
internal partial interface IFileDialogEvents
{
    [PreserveSig] int OnFileOk(nint dialog);
    [PreserveSig] int OnFolderChanging(nint dialog, nint folder);
    [PreserveSig] int OnFolderChange(nint dialog);
    [PreserveSig] int OnSelectionChange(nint dialog);
    [PreserveSig] int OnShareViolation(nint dialog, nint item, out uint response);
    [PreserveSig] int OnTypeChange(nint dialog);
    [PreserveSig] int OnOverwrite(nint dialog, nint item, out uint response);
}
[GeneratedComInterface, Guid("00000114-0000-0000-C000-000000000046")]
internal partial interface IOleWindow
{
    [PreserveSig] int GetWindow(out nint window);
    [PreserveSig] int ContextSensitiveHelp([MarshalAs(UnmanagedType.Bool)] bool enter);
}
[GeneratedComClass]
internal sealed partial class FileDialogEvents(Action onReady) : IFileDialogEvents
{
    private int Ready() { try { onReady(); return 0; } catch { return unchecked((int)0x80004005); } }
    public int OnFileOk(nint dialog) => Ready();
    public int OnFolderChanging(nint dialog, nint folder) => 0;
    public int OnFolderChange(nint dialog) => Ready();
    public int OnSelectionChange(nint dialog) => Ready();
    public int OnShareViolation(nint dialog, nint item, out uint response) { response = 0; return 0; }
    public int OnTypeChange(nint dialog) => Ready();
    public int OnOverwrite(nint dialog, nint item, out uint response) { response = 0; return 0; }
}
