using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NetWiv.Desktop.Services;

internal sealed unsafe partial class WindowsMenuDriver : IMenuDriver, IMenuActionDriver, IMenuPopupDriver, IMenuReclamationDriver, IApplicationMenuDriver
{
    private const nuint SubclassId = 0x4E57564D;
    private static readonly ConcurrentDictionary<nint, WindowsMenuDriver> Owners = new();
    private readonly Dictionary<nint, Attachment> live = [];
    private readonly Dictionary<CommandPath, uint> commandIds = [];
    private static int nextCommandId;
    private readonly QueuedUiDispatcher? dispatcher;
    private MenuSnapshot? applicationMenu;
    public bool SupportsApplicationMenu => dispatcher?.TopLevels is not null;
    private readonly Action<AboutMetadata?, INativeWindowHandle, Func<bool>, MenuSnapshot, long>? showAbout;
    internal WindowsMenuDriver(Action<AboutMetadata?, INativeWindowHandle, Func<bool>, MenuSnapshot, long>? showAbout = null,
        IUiDispatcher? dispatcher = null)
    {
        this.dispatcher = dispatcher as QueuedUiDispatcher;
        this.showAbout = showAbout;
        if (SupportsApplicationMenu) ((HashSet<MenuAction>)SupportedActions).Add(MenuAction.BringAllToFront);
        if (showAbout is not null) ((HashSet<MenuAction>)SupportedActions).Add(MenuAction.About);
    }
    public Action<long>? Activate { get; set; }
    public Action<nint>? WindowDestroyed { get; set; }
    public IReadOnlySet<MenuAction> SupportedActions { get; } = new HashSet<MenuAction>
    { MenuAction.None, MenuAction.Undo, MenuAction.Redo, MenuAction.Cut, MenuAction.Copy, MenuAction.Paste, MenuAction.SelectAll,
        MenuAction.Quit, MenuAction.Fullscreen, MenuAction.Hide, MenuAction.Minimize, MenuAction.Maximize, MenuAction.Restore, MenuAction.CloseWindow };

    public void Release(IReadOnlySet<long> nodes)
    {
        bool References(CommandPath path) => nodes.Contains(path.Node) || path.Parent is not null && References(path.Parent);
        foreach (var path in commandIds.Keys.Where(References).ToArray()) commandIds.Remove(path);
    }

    public void ShowPopup(MenuSnapshot snapshot, INativeWindowHandle parent, PhysicalPoint? position, Action closed)
    {
        try
        {
            if (parent.Platform != "windows" || GetWindowThreadProcessId(parent.Handle, null) != GetCurrentThreadId())
                throw new ArgumentException("Popup parent must be a live Windows window owned by the current UI thread.", nameof(parent));
            using var native = Prepare(snapshot, true);
            var point = position ?? CursorPosition();
            SetForegroundWindow(parent.Handle);
            var command = TrackPopupMenuEx(native.Menu, 0x100 | 0x80 | 2, point.X, point.Y, parent.Handle, 0);
            if (command == 0 && Marshal.GetLastPInvokeError() != 0) throw LastError("TrackPopupMenuEx");
            PostMessageW(parent.Handle, 0, 0, 0);
            if (command != 0) ExecuteCommand(native, command, parent.Handle, parent);
        }
        finally { closed(); }
    }

    private static PhysicalPoint CursorPosition()
    {
        if (!GetCursorPos(out var point)) throw LastError("GetCursorPos");
        return new PhysicalPoint(point.X, point.Y);
    }

    internal void ExecuteCommand(NativeMenu menu, uint command, nint window, INativeWindowHandle? popupParent = null)
    {
        if (!menu.EnabledCommands.Contains(command) || !menu.Commands.TryGetValue(command, out var logical)) return;
        var root = menu.Snapshot?.Root;
        var path = menu.Paths?.GetValueOrDefault(command);
        var action = menu.Actions.GetValueOrDefault(command);
        bool Current() => root is null || path?.Matches(root, action) == true;
        if (!Current()) return;
        if (action != MenuAction.None)
        {
            if (action == MenuAction.About)
            {
                var parent = popupParent ?? (live.TryGetValue(window, out var attachment) ? attachment.Parent : null);
                if (parent is null || showAbout is null) throw new NotSupportedException("About requires an owned menu parent and dialog service.");
                var metadata = menu.About[command];
                showAbout(metadata, parent, () => popupParent is not null || live.TryGetValue(window, out var current)
                    && current.Native.EnabledCommands.Contains(command) && current.Native.Actions.GetValueOrDefault(command) == MenuAction.About
                    && ReferenceEquals(current.Native.About.GetValueOrDefault(command), metadata), menu.Snapshot!, logical);
            }
            else if (action is MenuAction.Fullscreen or MenuAction.Undo or MenuAction.Redo or MenuAction.Cut or MenuAction.Copy or MenuAction.Paste or MenuAction.SelectAll)
            {
                var target = popupParent is null ? live.GetValueOrDefault(window)?.MenuTarget : popupParent as IWindowMenuTarget;
                if (target is null) throw new NotSupportedException("This menu role requires a NetWiv WebView window.");
                if (action == MenuAction.Fullscreen) target.ToggleFullscreen();
                else target.ExecuteEdit(Enum.Parse<EditCommand>(action.ToString()));
            }
            else if (action == MenuAction.BringAllToFront) BringAllToFront(window);
            else if (action == MenuAction.Quit) PostQuitMessage(0);
            else if (action == MenuAction.Hide) ShowWindow(window, 0);
            else
            {
                nuint systemCommand = action switch
                {
                    MenuAction.CloseWindow => 0xF060, MenuAction.Minimize => 0xF020,
                    MenuAction.Maximize => 0xF030, MenuAction.Restore => 0xF120,
                    _ => throw new NotSupportedException("Unsupported native menu action.")
                };
                if (!PostMessageW(window, 0x112, systemCommand, 0)) throw LastError("PostMessage native menu action");
            }
        }
        if (root is not null && Activate is not null) root.Owner.ActivateOccurrence(logical, Current);
        else Activate?.Invoke(logical);
    }

    private void BringAllToFront(nint source)
    {
        // SetWindowPos can synchronously close another window through its message handler.
        var windows = dispatcher!.TopLevels!;
        foreach (var target in windows.OrderBy(item => item.Handle == source).ToArray())
        {
            if (!windows.Contains(target) || target.Platform != "windows") continue;
            var handle = target.Handle;
            if (IsWindowVisible(handle) == 0 || IsIconic(handle) != 0) continue;
            const uint noSizeMoveOrActivation = 0x0001 | 0x0002 | 0x0010;
            if (SetWindowPos(handle, 0, 0, 0, 0, 0, noSizeMoveOrActivation) == 0) throw LastError("SetWindowPos");
        }
    }

    public void Replace(IReadOnlyList<MenuAttachmentSnapshot> attachments)
    {
        var fallback = attachments.SingleOrDefault(a => a.Placement == MenuPlacement.Application)?.Menu;
        var windows = attachments.Where(a => a.Placement == MenuPlacement.Window).ToDictionary(a => a.Window);
        if (fallback is not null)
        {
            if (dispatcher?.TopLevels is null) throw new NotSupportedException("Application menus require the Windows backend dispatcher.");
            if (applicationMenu is null && dispatcher.TopLevelAdded is not null)
                throw new InvalidOperationException("An application menu already owns this dispatcher.");
            foreach (var window in dispatcher.TopLevels)
                if (window.Handle != 0) windows.TryAdd(window.Handle, DefaultAttachment(window, fallback));
        }
        ReplaceWindows(windows.Values, append: false);
        if (dispatcher is not null && (applicationMenu is not null || fallback is not null))
            dispatcher.TopLevelAdded = fallback is null ? null : AttachDefault;
        applicationMenu = fallback;
    }

    private static MenuAttachmentSnapshot DefaultAttachment(INativeWindowHandle window, MenuSnapshot menu) =>
        new(window.Handle, window.Platform, menu, MenuTarget: window as IWindowMenuTarget);

    private void AttachDefault(INativeWindowHandle window)
    {
        if (applicationMenu is not null && !live.ContainsKey(window.Handle))
            ReplaceWindows([DefaultAttachment(window, applicationMenu)], append: true);
    }

    private void ReplaceWindows(IEnumerable<MenuAttachmentSnapshot> attachments, bool append)
    {
        var prepared = new Dictionary<nint, Attachment>();
        var addedSubclasses = new List<nint>();
        var applied = new List<nint>();
        try
        {
            foreach (var desired in attachments)
            {
                if (desired.Platform != "windows") throw new PlatformNotSupportedException("This menu adapter requires a Windows window.");
                if (GetWindowThreadProcessId(desired.Window, null) != GetCurrentThreadId())
                    throw new InvalidOperationException("The window must belong to the current UI thread.");
                if (!live.ContainsKey(desired.Window) && Owners.ContainsKey(desired.Window))
                    throw new InvalidOperationException("This window already has a NetWiv menu owner.");
                var native = Prepare(desired.Menu, false);
                var original = live.TryGetValue(desired.Window, out var old) ? old.Original : GetMenu(desired.Window);
                prepared.Add(desired.Window, new Attachment(native, original, old?.Parent ?? new MenuParent(desired.Window), desired.MenuTarget));
            }
            foreach (var window in prepared.Keys.Where(w => !live.ContainsKey(w)))
            {
                if (!Owners.TryAdd(window, this)) throw new InvalidOperationException("This window already has a NetWiv menu owner.");
                if (!SetWindowSubclass(window, &SubclassProc, SubclassId, 0))
                {
                    Owners.TryRemove(window, out _);
                    throw LastError("SetWindowSubclass");
                }
                addedSubclasses.Add(window);
            }
            foreach (var window in append ? prepared.Keys : live.Keys.Union(prepared.Keys))
            {
                var target = prepared.TryGetValue(window, out var replacement) ? replacement.Native.Menu : live[window].Original;
                if (!SetMenu(window, target)) throw LastError("SetMenu");
                applied.Add(window);
                if (!DrawMenuBar(window)) throw LastError("DrawMenuBar");
            }
        }
        catch (Exception failure)
        {
            var errors = new List<Exception> { failure };
            foreach (var window in applied.AsEnumerable().Reverse())
            {
                var previous = live.TryGetValue(window, out var old) ? old.Native.Menu : prepared[window].Original;
                if (!SetMenu(window, previous)) errors.Add(LastError("SetMenu rollback"));
                DrawMenuBar(window);
            }
            foreach (var window in addedSubclasses)
            {
                RemoveWindowSubclass(window, &SubclassProc, SubclassId);
                Owners.TryRemove(window, out _);
            }
            // A failed rollback means an HWND might still reference a prepared menu.
            // Never free those handles behind the OS; surface the fatal failure.
            if (errors.Count > 1) throw new AggregateException("Native menu rollback failed; close the affected windows before releasing the service.", errors);
            foreach (var item in prepared.Values) item.Native.Dispose();
            throw;
        }
        if (!append)
        {
            foreach (var window in live.Keys.Where(w => !prepared.ContainsKey(w)))
            {
                live[window].Parent.Close();
                RemoveWindowSubclass(window, &SubclassProc, SubclassId);
                Owners.TryRemove(window, out _);
            }
            foreach (var old in live.Values) old.Native.Dispose();
            live.Clear();
        }
        foreach (var pair in prepared) live.Add(pair.Key, pair.Value);
    }

    internal bool PreTranslateMessage(nint window, uint message, nuint wParam, nint lParam)
    {
        if (message is not (0x100 or 0x101 or 0x104 or 0x105)) return false;
        var root = GetAncestor(window, 2);
        if (!live.TryGetValue(root, out var attachment) || attachment.Native.Accelerators == 0) return false;
        var msg = new NativeMessage { Window = window, Message = message, WParam = wParam, LParam = lParam };
        return TranslateAcceleratorW(root, attachment.Native.Accelerators, ref msg) != 0;
    }

    internal NativeMenu Prepare(MenuSnapshot snapshot, bool popup)
    {
        var effectiveShortcuts = new Dictionary<(uint Key, ShortcutModifiers Modifiers), long>();
        foreach (var pair in snapshot.Shortcuts)
        {
            var effective = (WindowsShortcutKeys.VirtualKey(pair.Key.Key), WindowsShortcutKeys.Modifiers(pair.Key));
            if (effective.Item2.HasFlag(ShortcutModifiers.Super))
                throw new NotSupportedException("Windows-key menu accelerators are unsupported. Use global hotkeys.");
            if (effectiveShortcuts.TryGetValue(effective, out var previous) && previous != pair.Value)
                throw new InvalidOperationException("Two menu items resolve to the same Windows accelerator.");
            effectiveShortcuts[effective] = pair.Value;
        }
        var commands = new Dictionary<uint, long>();
        var paths = new Dictionary<uint, CommandPath>();
        var enabledCommands = new HashSet<uint>();
        var acceleratorCommands = new Dictionary<long, uint>();
        var actions = new Dictionary<uint, MenuAction>();
        var about = new Dictionary<uint, AboutMetadata?>();
        var bitmaps = new Dictionary<long, nint>();
        nint Build(MenuEntry[] entries, bool isPopup, bool parentEnabled, CommandPath? parentPath)
        {
            var menu = isPopup ? CreatePopupMenu() : CreateMenu();
            if (menu == 0) throw LastError("CreateMenu");
            try
            {
                uint position = 0;
                foreach (var entry in entries)
                {
                    var enabled = parentEnabled && entry.Options.Enabled;
                    var path = new CommandPath(parentPath, entry.Id);
                    if (!SupportedActions.Contains(entry.Options.Action)) throw new NotSupportedException("Unsupported native menu action.");
                    uint flags = entry.Options.Enabled ? 0u : 3u;
                    if (entry.Options.Checked) flags |= 8;
                    nuint identifier;
                    string? text = entry.Options.Text.Replace("&", "&&", StringComparison.Ordinal);
                    if (entry.Options.Shortcut is { } shortcut) text += "\t" + Format(shortcut);
                    nint child = 0;
                    if (entry.Submenu)
                    {
                        child = Build(entry.Children, true, enabled, path);
                        identifier = (nuint)child;
                        flags |= 0x10;
                    }
                    else if (entry.Separator)
                    {
                        identifier = 0;
                        flags |= 0x800;
                        text = null;
                    }
                    else
                    {
                        if (!commandIds.TryGetValue(path, out var command))
                        {
                            command = AllocateCommandId();
                            commandIds.Add(path, command);
                        }
                        commands[command] = entry.Id;
                        paths[command] = path;
                        if (enabled) { enabledCommands.Add(command); acceleratorCommands.TryAdd(entry.Id, command); }
                        if (entry.Options.Action != MenuAction.None) actions[command] = entry.Options.Action;
                        if (entry.Options.Action == MenuAction.About) about[command] = entry.Options.About;
                        identifier = command;
                    }
                    if (!AppendMenuW(menu, flags, identifier, text))
                    {
                        if (child != 0) DestroyMenu(child);
                        throw LastError("AppendMenu");
                    }
                    if (entry.Options.Icon is { } image)
                    {
                        if (!bitmaps.TryGetValue(entry.Id, out var bitmap))
                        {
                            bitmap = WindowsImages.CreateBitmap(image, true);
                            bitmaps.Add(entry.Id, bitmap);
                        }
                        var info = new MenuItemInfo { Size = (uint)sizeof(MenuItemInfo), Mask = 0x80, Bitmap = bitmap };
                        if (!SetMenuItemInfoW(menu, position, true, ref info)) throw LastError("SetMenuItemInfo");
                    }
                    position++;
                }
                return menu;
            }
            catch { DestroyMenu(menu); throw; }
        }

        nint root;
        try { root = Build(snapshot.Items, popup, true, null); }
        catch { foreach (var bitmap in bitmaps.Values) WindowsImages.ReleaseBitmap(bitmap); throw; }
        nint accelerators = 0;
        try
        {
            if (effectiveShortcuts.Count != 0)
            {
                if (effectiveShortcuts.Count > short.MaxValue) throw new InvalidOperationException("Windows accelerator tables support at most 32767 shortcuts.");
                var table = effectiveShortcuts.Select(pair => new Accelerator
                {
                    Flags = (byte)(1 | (pair.Key.Modifiers.HasFlag(ShortcutModifiers.Shift) ? 4 : 0)
                        | (pair.Key.Modifiers.HasFlag(ShortcutModifiers.Control) ? 8 : 0)
                        | (pair.Key.Modifiers.HasFlag(ShortcutModifiers.Alt) ? 16 : 0)),
                    Key = (ushort)pair.Key.Key,
                    Command = (ushort)acceleratorCommands[pair.Value]
                }).ToArray();
                fixed (Accelerator* p = table) accelerators = CreateAcceleratorTableW(p, table.Length);
                if (accelerators == 0) throw LastError("CreateAcceleratorTable");
            }
            return new NativeMenu(root, accelerators, commands, enabledCommands, actions, bitmaps.Values.ToArray(), about, snapshot, paths);
        }
        catch { DestroyMenu(root); if (accelerators != 0) DestroyAcceleratorTable(accelerators); foreach (var bitmap in bitmaps.Values) WindowsImages.ReleaseBitmap(bitmap); throw; }
    }

    private static string Format(Shortcut shortcut)
    {
        var key = WindowsShortcutKeys.VirtualKey(shortcut.Key);
        var modifiers = WindowsShortcutKeys.Modifiers(shortcut);
        var name = key is >= 0x30 and <= 0x5A ? ((char)key).ToString()
            : key is >= 0x70 and <= 0x87 ? "F" + (key - 0x6F) : "VK " + key.ToString("X2");
        return (modifiers.HasFlag(ShortcutModifiers.Control) ? "Ctrl+" : "")
            + (modifiers.HasFlag(ShortcutModifiers.Alt) ? "Alt+" : "")
            + (modifiers.HasFlag(ShortcutModifiers.Shift) ? "Shift+" : "") + name;
    }

    private static uint AllocateCommandId()
    {
        while (true)
        {
            var previous = Volatile.Read(ref nextCommandId);
            if (previous == ushort.MaxValue) throw new InvalidOperationException("Windows command IDs are exhausted for this process.");
            if (Interlocked.CompareExchange(ref nextCommandId, previous + 1, previous) == previous) return (uint)(previous + 1);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint SubclassProc(nint window, uint message, nuint wParam, nint lParam, nuint id, nuint data)
    {
        using var scope = UiExecutionContext.Suppress();
        try
        {
            if (Owners.TryGetValue(window, out var owner) && owner.live.TryGetValue(window, out var attachment))
            {
                if (message == 0x111 && lParam == 0 && (wParam >> 16) <= 1
                    && attachment.Native.Commands.TryGetValue((uint)(wParam & 0xFFFF), out var logical))
                {
                    owner.ExecuteCommand(attachment.Native, (uint)(wParam & 0xFFFF), window);
                    return 0;
                }
                if (message == 0x82)
                {
                    attachment.Parent.Close();
                    SetMenu(window, attachment.Original);
                    owner.live.Remove(window);
                    RemoveWindowSubclass(window, &SubclassProc, SubclassId);
                    Owners.TryRemove(window, out _);
                    attachment.Native.Dispose();
                    owner.WindowDestroyed?.Invoke(window);
                }
            }
        }
        catch { /* No managed exception may cross the window callback. */ }
        return DefSubclassProc(window, message, wParam, lParam);
    }

    public void Dispose() { if (live.Count != 0 || applicationMenu is not null) Replace([]); }
    private sealed record Attachment(NativeMenu Native, nint Original, MenuParent Parent, IWindowMenuTarget? MenuTarget);
    private sealed class MenuParent(nint window) : INativeWindowHandle
    {
        public nint Handle { get; private set; } = window;
        public string Platform => "windows";
        internal void Close() => Handle = 0;
    }

    internal sealed class NativeMenu(nint menu, nint accelerators, IReadOnlyDictionary<uint, long> commands, IReadOnlySet<uint> enabledCommands,
        IReadOnlyDictionary<uint, MenuAction> actions, nint[] bitmaps, IReadOnlyDictionary<uint, AboutMetadata?>? about = null, MenuSnapshot? snapshot = null,
        IReadOnlyDictionary<uint, CommandPath>? paths = null) : IDisposable
    {
        public nint Menu { get; } = menu;
        public nint Accelerators { get; } = accelerators;
        public IReadOnlyDictionary<uint, long> Commands { get; } = commands;
        public IReadOnlySet<uint> EnabledCommands { get; } = enabledCommands;
        public IReadOnlyDictionary<uint, MenuAction> Actions { get; } = actions;
        public IReadOnlyDictionary<uint, AboutMetadata?> About { get; } = about ?? new Dictionary<uint, AboutMetadata?>();
        internal MenuSnapshot? Snapshot { get; } = snapshot;
        internal IReadOnlyDictionary<uint, CommandPath>? Paths { get; } = paths;
        public void Dispose() { if (Accelerators != 0) DestroyAcceleratorTable(Accelerators); if (Menu != 0) DestroyMenu(Menu); foreach (var bitmap in bitmaps) WindowsImages.ReleaseBitmap(bitmap); }
    }

    internal static Win32Exception LastError(string operation) => new(Marshal.GetLastPInvokeError(), operation + " failed.");
    [StructLayout(LayoutKind.Sequential)] private struct Accelerator { public byte Flags; public ushort Key; public ushort Command; }
    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X; public int Y; }
    [StructLayout(LayoutKind.Sequential)] private struct MenuItemInfo
    {
        public uint Size; public uint Mask; public uint Type; public uint State; public uint Id;
        public nint Submenu; public nint CheckedBitmap; public nint UncheckedBitmap; public nuint Data;
        public nint Text; public uint TextLength; public nint Bitmap;
    }
    [StructLayout(LayoutKind.Sequential)] private struct NativeMessage
    { public nint Window; public uint Message; public nuint WParam; public nint LParam; public uint Time; public int X; public int Y; public uint Private; }
    [LibraryImport("user32", SetLastError = true)] private static partial nint CreateMenu();
    [LibraryImport("user32", SetLastError = true)] private static partial nint CreatePopupMenu();
    [LibraryImport("user32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)] private static partial bool AppendMenuW(nint menu, uint flags, nuint id, string? text);
    [LibraryImport("user32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DestroyMenu(nint menu);
    [LibraryImport("user32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetMenuItemInfoW(nint menu, uint item, [MarshalAs(UnmanagedType.Bool)] bool byPosition, ref MenuItemInfo info);
    [LibraryImport("user32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetMenu(nint window, nint menu);
    [LibraryImport("user32")] private static partial nint GetMenu(nint window);
    [LibraryImport("user32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DrawMenuBar(nint window);
    [LibraryImport("user32", SetLastError = true)] private static partial nint CreateAcceleratorTableW(Accelerator* entries, int count);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DestroyAcceleratorTable(nint table);
    [LibraryImport("user32")] private static partial int TranslateAcceleratorW(nint window, nint table, ref NativeMessage message);
    [LibraryImport("user32")] private static partial nint GetAncestor(nint window, uint flags);
    [LibraryImport("user32")] private static partial uint GetWindowThreadProcessId(nint window, uint* process);
    [LibraryImport("user32")] private static partial int IsWindowVisible(nint window);
    [LibraryImport("user32")] private static partial int IsIconic(nint window);
    [LibraryImport("user32", SetLastError = true)] private static partial int SetWindowPos(nint window, nint after, int x, int y, int cx, int cy, uint flags);
    [LibraryImport("user32")] private static partial int ShowWindow(nint window, int command);
    [LibraryImport("user32")] private static partial void PostQuitMessage(int code);
    [LibraryImport("user32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool PostMessageW(nint window, uint message, nuint wParam, nint lParam);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetForegroundWindow(nint window);
    [LibraryImport("user32", SetLastError = true)] private static partial uint TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint window, nint parameters);
    [LibraryImport("user32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetCursorPos(out NativePoint point);
    [LibraryImport("kernel32")] private static partial uint GetCurrentThreadId();
    [LibraryImport("comctl32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowSubclass(nint window, delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nuint, nuint, nint> callback, nuint id, nuint data);
    [LibraryImport("comctl32")] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RemoveWindowSubclass(nint window, delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nuint, nuint, nint> callback, nuint id);
    [LibraryImport("comctl32")] private static partial nint DefSubclassProc(nint window, uint message, nuint wParam, nint lParam);
}
