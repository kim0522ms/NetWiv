using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

/// <summary>Activates a button only in the uniquely titled dialog on this fixture's own STA thread.</summary>
internal sealed unsafe partial class DialogAutomation : IDisposable
{
    private const uint Tick = 0x8000 + 0x425;
    private const nuint Subclass = 0x4E575654;
    private static readonly ConcurrentDictionary<nint, DialogAutomation> Owners = new();
    private readonly string title;
    private readonly int button;
    private readonly bool taskDialog;
    private readonly Action? onFound;
    private readonly bool selectAllFolders;
    private readonly Action? onOwnedPrompt;
    private nint clickedDialog;
    private bool promptObserved;
    private bool selectionPrepared;
    private Task? selection;
    private readonly uint thread;
    private readonly Timer timer;
    private nint broker;
    private bool clicked;
    private Exception? failure;

    internal DialogAutomation(string title, int button, bool taskDialog, Action? onFound = null, bool selectAllFolders = false, Action? onOwnedPrompt = null)
    {
        this.title = title; this.button = button; this.taskDialog = taskDialog;
        this.onFound = onFound;
        this.selectAllFolders = selectAllFolders;
        this.onOwnedPrompt = onOwnedPrompt;
        thread = GetCurrentThreadId();
        broker = CreateWindowExW(0, "STATIC", "", 0x80000000, 0, 0, 0, 0, 0, 0, 0, 0);
        if (broker == 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        Owners[broker] = this;
        if (!SetWindowSubclass(broker, &BrokerProcedure, Subclass, 0))
        {
            Owners.TryRemove(broker, out _); DestroyWindow(broker); broker = 0;
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        }
        timer = new Timer(_ =>
        {
            var window = Volatile.Read(ref broker);
            if (window != 0) PostMessageW(window, Tick, 0, 0);
        }, null, 100, 100);
    }

    internal void ThrowIfFailed()
    {
        if (failure is not null) throw new InvalidOperationException("Owned dialog button activation failed.", failure);
        Check.That(clicked, "The unique owned native dialog must expose the requested enabled button.");
        if (onOwnedPrompt is not null) Check.That(promptObserved, "The invalid synthetic selection must display a dialog-owned validation prompt before cancellation.");
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint BrokerProcedure(nint window, uint message, nuint wParam, nint lParam, nuint id, nuint data)
    {
        if (message == Tick && Owners.TryGetValue(window, out var owner))
        {
            try { if (!owner.clicked || owner.onOwnedPrompt is not null && !owner.promptObserved) EnumThreadWindows(owner.thread, &FindDialog, window); }
            catch (Exception error) { owner.failure = error; }
            return 0;
        }
        return DefSubclassProc(window, message, wParam, lParam);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int FindDialog(nint window, nint state)
    {
        if (!Owners.TryGetValue(state, out var owner)) return 0;
        try
        {
            // The shell can give the validation prompt the same title and class as its owner.
            if (owner.clicked && window != owner.clickedDialog) return 1;
            if (!IsWindowVisible(window)) return 1;
            char* text = stackalloc char[256];
            var length = GetWindowTextW(window, text, 256);
            if (length != owner.title.Length || !new ReadOnlySpan<char>(text, length).SequenceEqual(owner.title.AsSpan())) return 1;
            char* name = stackalloc char[32];
            var classLength = GetClassNameW(window, name, 32);
            if (!new ReadOnlySpan<char>(name, classLength).SequenceEqual("#32770".AsSpan())) return 1;
            if (owner.clicked)
            {
                var popup = GetLastActivePopup(window);
                if (popup == 0 || popup == window || GetWindow(popup, 4) != window) return 0;
                var popupClassLength = GetClassNameW(popup, name, 32);
                if (!new ReadOnlySpan<char>(name, popupClassLength).SequenceEqual("#32770".AsSpan())) return 0;
                owner.promptObserved = true;
                owner.onOwnedPrompt!();
                return 0;
            }
            if (owner.onFound is { } action)
            {
                owner.clicked = true;
                action();
                return 0;
            }
            if (owner.selectAllFolders && !owner.selectionPrepared)
            {
                nint view = 0;
                EnumChildWindows(window, &FindShellView, (nint)(&view));
                if (view == 0) return 1;
                owner.selection = DialogSelection.SelectFolders(view);
                owner.selectionPrepared = true;
                return 0;
            }
            if (owner.selection is { } selection)
            {
                if (!selection.IsCompleted) return 0;
                selection.GetAwaiter().GetResult();
                owner.selection = null;
            }
            var control = GetDlgItem(window, owner.button);
            // TaskDialog uses DirectUI buttons, which do not expose child HWNDs.
            // Its documented TDM_CLICK_BUTTON message addresses the configured ID.
            if (!owner.taskDialog && (control == 0 || !IsWindowEnabled(control))) return 1;
            owner.clickedDialog = window;
            owner.clicked = true;
            if (owner.taskDialog) SendMessageW(window, 0x400 + 102, (nuint)owner.button, 0);
            else SendMessageW(window, 0x111, (nuint)owner.button, control);
            return 0;
        }
        catch (Exception error) { owner.failure = error; return 0; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int FindShellView(nint window, nint state)
    {
        char* name = stackalloc char[64];
        var length = GetClassNameW(window, name, 64);
        if (!new ReadOnlySpan<char>(name, length).SequenceEqual("SHELLDLL_DefView".AsSpan())) return 1;
        *(nint*)state = window;
        return 0;
    }

    public void Dispose()
    {
        timer.Dispose();
        var window = Interlocked.Exchange(ref broker, 0);
        if (window == 0) return;
        Owners.TryRemove(window, out _);
        RemoveWindowSubclass(window, &BrokerProcedure, Subclass);
        DestroyWindow(window);
    }

    [LibraryImport("kernel32")] private static partial uint GetCurrentThreadId();
    [LibraryImport("user32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)] private static partial nint CreateWindowExW(uint ex, string @class, string title, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint data);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DestroyWindow(nint window);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool PostMessageW(nint window, uint message, nuint wParam, nint lParam);
    [LibraryImport("user32")] private static partial nint SendMessageW(nint window, uint message, nuint wParam, nint lParam);
    [LibraryImport("user32")] private static partial nint GetLastActivePopup(nint window);
    [LibraryImport("user32")] private static partial nint GetWindow(nint window, uint command);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool EnumThreadWindows(uint thread, delegate* unmanaged[Stdcall]<nint, nint, int> callback, nint data);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool EnumChildWindows(nint parent, delegate* unmanaged[Stdcall]<nint, nint, int> callback, nint data);
    [LibraryImport("user32")] private static partial int GetWindowTextW(nint window, char* text, int capacity);
    [LibraryImport("user32")] private static partial int GetClassNameW(nint window, char* text, int capacity);
    [LibraryImport("user32")] private static partial nint GetDlgItem(nint window, int id);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool IsWindowVisible(nint window);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool IsWindowEnabled(nint window);
    [LibraryImport("comctl32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetWindowSubclass(nint window, delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nuint, nuint, nint> callback, nuint id, nuint data);
    [LibraryImport("comctl32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool RemoveWindowSubclass(nint window, delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nuint, nuint, nint> callback, nuint id);
    [LibraryImport("comctl32")] private static partial nint DefSubclassProc(nint window, uint message, nuint wParam, nint lParam);
}
