using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NetWiv.Desktop.Services;

internal sealed class LinuxMenuDriver(IUiDispatcher dispatcher, Action<MenuSnapshot, long, nint>? showAbout = null, bool x11 = false) : IMenuDriver, IMenuActionDriver, IMenuPopupDriver, IApplicationMenuDriver
{
    private readonly IUiDispatcher ui = dispatcher;
    private readonly Action? requestStop = (dispatcher as QueuedUiDispatcher)?.RequestApplicationStop;
    private MenuSnapshot? applicationMenu;
    private void AttachDefault(INativeWindowHandle window)
    {
        if (applicationMenu is null || live.ContainsKey(window.Handle)) return;
        ReplaceWindows([new(window.Handle, window.Platform, applicationMenu)], append: true);
    }
    private static readonly Dictionary<nint, LinuxMenuDriver> Owners = [];
    private readonly Dictionary<nint, Attachment> live = [];
    private readonly HashSet<Popup> popups = [];
    public bool SupportsApplicationMenu => ui is QueuedUiDispatcher { TopLevels: not null };
    public IReadOnlySet<MenuAction> SupportedActions { get; } = new HashSet<MenuAction>
    { MenuAction.Undo, MenuAction.Redo, MenuAction.Cut, MenuAction.Copy, MenuAction.Paste, MenuAction.SelectAll, MenuAction.Fullscreen, MenuAction.Hide, MenuAction.Minimize, MenuAction.Maximize, MenuAction.Restore, MenuAction.CloseWindow }
        .Concat(showAbout is null ? Array.Empty<MenuAction>() : new[] { MenuAction.About })
        .Concat(x11 && dispatcher is QueuedUiDispatcher { TopLevels: not null } ? new[] { MenuAction.BringAllToFront } : [])
        .Concat(dispatcher is QueuedUiDispatcher { RequestApplicationStop: not null } ? new[] { MenuAction.Quit } : []).ToHashSet();
    public Action<long>? Activate { get; set; }
    public Action<nint>? WindowDestroyed { get; set; }
    public void Replace(IReadOnlyList<MenuAttachmentSnapshot> attachments)
    {
        var fallback = attachments.SingleOrDefault(a => a.Placement == MenuPlacement.Application)?.Menu;
        var windows = attachments.Where(a => a.Placement == MenuPlacement.Window).ToDictionary(a => a.Window);
        var pump = ui as QueuedUiDispatcher;
        if (fallback is not null)
        {
            if (pump?.TopLevels is null) throw new NotSupportedException("Application menus require the GTK backend dispatcher.");
            if (applicationMenu is null && pump.TopLevelAdded is not null)
                throw new InvalidOperationException("An application menu already owns this dispatcher.");
            foreach (var window in pump.TopLevels)
                windows.TryAdd(window.Handle, new(window.Handle, window.Platform, fallback));
        }
        ReplaceWindows(windows.Values, append: false);
        if (pump is not null && (applicationMenu is not null || fallback is not null))
            pump.TopLevelAdded = fallback is null ? null : AttachDefault;
        applicationMenu = fallback;
    }

    private void ReplaceWindows(IEnumerable<MenuAttachmentSnapshot> attachments, bool append)
    {
        var prepared = new Dictionary<nint, NativeMenu>();
        var added = new Dictionary<nint, Attachment>();
        try
        {
            foreach (var snapshot in attachments)
            {
                if (snapshot.Platform != "gtk3") throw new PlatformNotSupportedException("GTK menus require a GtkWindow.");
                if (!live.ContainsKey(snapshot.Window) && Owners.ContainsKey(snapshot.Window))
                    throw new InvalidOperationException("The GTK window already has a NetWiv menu owner.");
                prepared.Add(snapshot.Window, Prepare(snapshot.Menu, false, snapshot.Window));
                if (!live.ContainsKey(snapshot.Window))
                {
                    if (Owners.ContainsKey(snapshot.Window)) throw new InvalidOperationException("The GTK window already has a NetWiv menu owner.");
                    Owners.Add(snapshot.Window, this);
                    try { added.Add(snapshot.Window, PrepareAttachment(snapshot.Window)); }
                    catch { Owners.Remove(snapshot.Window); throw; }
                }
            }
        }
        catch
        {
            foreach (var menu in prepared.Values) menu.Dispose();
            foreach (var attachment in added.Values)
            {
                LinuxNative.g_signal_handler_disconnect(attachment.Window, attachment.Signal);
                Owners.Remove(attachment.Window);
                attachment.ReleasePrepared();
            }
            throw;
        }
        foreach (var attachment in added.Values)
        {
            if (attachment.Content != 0) LinuxNative.gtk_container_remove(attachment.Window, attachment.Content);
            LinuxNative.gtk_container_add(attachment.Window, attachment.Box);
            if (attachment.Content != 0) LinuxNative.gtk_box_pack_start(attachment.Box, attachment.Content, 1, 1, 0);
            live.Add(attachment.Window, attachment);
        }
        foreach (var window in (append ? added.Keys.ToArray() : live.Keys.ToArray()))
        {
            var attachment = live[window];
            if (attachment.Menu is { } old)
            {
                LinuxNative.gtk_window_remove_accel_group(window, old.Accelerators);
                LinuxNative.gtk_container_remove(attachment.Box, old.Widget);
                old.Dispose();
                attachment.Menu = null;
            }
            if (prepared.TryGetValue(window, out var menu))
            {
                attachment.Menu = menu;
                LinuxNative.gtk_box_pack_start(attachment.Box, menu.Widget, 0, 0, 0);
                LinuxMenuNative.gtk_box_reorder_child(attachment.Box, menu.Widget, 0);
                LinuxNative.gtk_window_add_accel_group(window, menu.Accelerators);
                LinuxNative.gtk_widget_show_all(menu.Widget);
                LinuxNative.gtk_widget_show(attachment.Box);
            }
            else Detach(window, false);
        }
    }
    private unsafe Attachment PrepareAttachment(nint window)
    {
        var content = LinuxNative.gtk_bin_get_child(window);
        if (content != 0) LinuxNative.g_object_ref(content);
        var box = LinuxNative.g_object_ref_sink(LinuxNative.gtk_box_new(1, 0));
        var attachment = new Attachment(this, window, content, box);
        var root = GCHandle.ToIntPtr(GCHandle.Alloc(attachment));
        attachment.Signal = LinuxNative.g_signal_connect_data(window, "destroy", (nint)(delegate* unmanaged[Cdecl]<nint, nint, void>)&WindowGone,
            root, (nint)(delegate* unmanaged[Cdecl]<nint, nint, void>)&ReleaseSignal, 0);
        if (attachment.Signal == 0) { GCHandle.FromIntPtr(root).Free(); attachment.ReleasePrepared(); throw new InvalidOperationException("GTK rejected window lifetime tracking."); }
        return attachment;
    }
    internal NativeMenu Prepare(MenuSnapshot snapshot, bool popup, nint window = 0)
    {
        var group = LinuxNative.gtk_accel_group_new();
        var projection = new Projection();
        var used = new Dictionary<(uint, uint), long>();
        nint Build(MenuEntry[] entries, bool isPopup, bool parentEnabled = true, CommandPath? parentPath = null)
        {
            var menu = LinuxNative.g_object_ref_sink(isPopup ? LinuxNative.gtk_menu_new() : LinuxNative.gtk_menu_bar_new());
            try
            {
                foreach (var entry in entries)
                {
                    var action = entry.Options.Action;
                    if (action != MenuAction.None && (!SupportedActions.Contains(action) || entry.Submenu || entry.Separator ||
                        window == 0 && action is not (MenuAction.Quit or MenuAction.BringAllToFront)))
                        throw new NotSupportedException("The GTK menu action requires a supported action on a window menu or popup item.");
                    var enabled = parentEnabled && entry.Options.Enabled;
                    var path = new CommandPath(parentPath, entry.Id);
                    var widget = entry.Separator ? LinuxNative.gtk_separator_menu_item_new() : entry.Submenu || !(entry.Options.Checked || entry.Options.CheckOnActivate)
                        ? LinuxNative.gtk_menu_item_new_with_label(entry.Options.Text) : LinuxNative.gtk_check_menu_item_new_with_label(entry.Options.Text);
                    LinuxNative.gtk_menu_shell_append(menu, widget);
                    if (!entry.Separator && (entry.Options.Icon is not null || entry.Options.ThemeIcon is not null))
                    {
                        var oldLabel = LinuxNative.gtk_bin_get_child(widget);
                        if (oldLabel != 0) LinuxNative.gtk_container_remove(widget, oldLabel);
                        var content = LinuxNative.gtk_box_new(0, 6);
                        nint image;
                        if (entry.Options.Icon is { } icon)
                        {
                            var pixbuf = LinuxDesktopServices.CreatePixbuf(icon);
                            try { image = LinuxMenuNative.gtk_image_new_from_pixbuf(pixbuf); }
                            finally { LinuxNative.g_object_unref(pixbuf); }
                        }
                        else image = LinuxMenuNative.gtk_image_new_from_icon_name(entry.Options.ThemeIcon!, 1);
                        LinuxNative.gtk_box_pack_start(content, image, 0, 0, 0);
                        LinuxNative.gtk_box_pack_start(content, LinuxDialogNative.gtk_label_new(entry.Options.Text), 1, 1, 0);
                        LinuxNative.gtk_container_add(widget, content);
                    }
                    LinuxNative.gtk_widget_set_sensitive(widget, entry.Options.Enabled ? 1 : 0);
                    if (entry.Submenu)
                    {
                        var child = Build(entry.Children, true, enabled, path);
                        LinuxNative.gtk_menu_item_set_submenu(widget, child);
                        LinuxNative.g_object_unref(child);
                    }
                    else if (!entry.Separator)
                    {
                        if (entry.Options.Checked) LinuxNative.gtk_check_menu_item_set_active(widget, 1);
                        ConnectActivation(widget, entry.Id, entry.Options.Action, entry.Options.Checked || entry.Options.CheckOnActivate ? entry.Options.Checked : null, snapshot, window, enabled, path, projection);
                        if (entry.Options.Shortcut is { } shortcut && enabled)
                        {
                            var key = Resolve(shortcut);
                            if (used.TryGetValue(key, out var old) && old != entry.Id) throw new InvalidOperationException("Menu shortcuts collide after Linux modifier resolution.");
                            used[key] = entry.Id;
                            LinuxNative.gtk_widget_add_accelerator(widget, "activate", group, key.Item1, key.Item2, 1);
                        }
                    }
                }
                return menu;
            }
            catch { LinuxNative.gtk_widget_destroy(menu); LinuxNative.g_object_unref(menu); throw; }
        }
        try { return new NativeMenu(Build(snapshot.Items, popup), group, projection); }
        catch { projection.Disposed = true; LinuxNative.g_object_unref(group); throw; }
    }
    private unsafe void ConnectActivation(nint widget, long id, MenuAction action, bool? checkState, MenuSnapshot snapshot, nint window,
        bool enabled, CommandPath path, Projection projection)
    {
        var activation = new Activation(this, id, action, checkState, snapshot, window == 0 ? 0 : LinuxNative.g_object_ref(window), enabled, path, projection);
        var root = GCHandle.ToIntPtr(GCHandle.Alloc(activation));
        if (LinuxNative.g_signal_connect_data(widget, "activate", (nint)(delegate* unmanaged[Cdecl]<nint, nint, void>)&Activated,
            root, (nint)(delegate* unmanaged[Cdecl]<nint, nint, void>)&ReleaseSignal, 0) == 0)
        { if (activation.Window != 0) LinuxNative.g_object_unref(activation.Window); GCHandle.FromIntPtr(root).Free(); throw new InvalidOperationException("GTK rejected a menu activation handler."); }
    }
    internal static (uint Key, uint Modifiers) Resolve(Shortcut shortcut)
    {
        var name = shortcut.Key.ToString();
        if (name.Length == 1) name = name.ToLowerInvariant();
        else if (name.Length == 2 && name[0] == 'D') name = name[1..];
        else name = shortcut.Key switch
        {
            ShortcutKey.Enter => "Return", ShortcutKey.Escape => "Escape", ShortcutKey.Space => "space", ShortcutKey.Backspace => "BackSpace",
            ShortcutKey.PageUp => "Page_Up", ShortcutKey.PageDown => "Page_Down", ShortcutKey.Minus => "minus", ShortcutKey.Equal => "equal",
            ShortcutKey.LeftBracket => "bracketleft", ShortcutKey.RightBracket => "bracketright", ShortcutKey.Backslash => "backslash",
            ShortcutKey.Semicolon => "semicolon", ShortcutKey.Quote => "apostrophe", ShortcutKey.Comma => "comma", ShortcutKey.Period => "period",
            ShortcutKey.Slash => "slash", ShortcutKey.Backquote => "grave", _ => name
        };
        var key = LinuxNative.gdk_keyval_from_name(name);
        if (key is 0 or 0xffffff) throw new NotSupportedException("The key has no GTK key symbol.");
        uint modifiers = 0;
        if (shortcut.Modifiers.HasFlag(ShortcutModifiers.Shift)) modifiers |= 1;
        if ((shortcut.Modifiers & (ShortcutModifiers.Control | ShortcutModifiers.Primary)) != 0) modifiers |= 4;
        if (shortcut.Modifiers.HasFlag(ShortcutModifiers.Alt)) modifiers |= 8;
        if (shortcut.Modifiers.HasFlag(ShortcutModifiers.Super)) modifiers |= 1u << 26;
        return (key, modifiers);
    }
    private void Detach(nint window, bool destroyed)
    {
        if (!live.Remove(window, out var attachment)) return;
        Owners.Remove(window);
        if (!destroyed)
        {
            LinuxNative.g_signal_handler_disconnect(window, attachment.Signal);
            if (attachment.Menu is { } native) LinuxNative.gtk_window_remove_accel_group(window, native.Accelerators);
            if (attachment.Content != 0) LinuxNative.gtk_container_remove(attachment.Box, attachment.Content);
            LinuxNative.gtk_container_remove(window, attachment.Box);
            if (attachment.Content != 0) LinuxNative.gtk_container_add(window, attachment.Content);
        }
        attachment.Menu?.Dispose();
        attachment.Menu = null;
        attachment.ReleasePrepared();
        if (destroyed) WindowDestroyed?.Invoke(window);
    }
    public unsafe void ShowPopup(MenuSnapshot menu, INativeWindowHandle parent, PhysicalPoint? position, Action closed)
    {
        if (parent.Platform != "gtk3") throw new PlatformNotSupportedException("GTK popups require a GtkWindow.");
        var nativeWindow = LinuxMenuNative.gtk_widget_get_window(parent.Handle);
        if (nativeWindow == 0) throw new InvalidOperationException("The popup parent must be realized.");
        var wayland = LinuxNative.Utf8(LinuxNative.g_type_name_from_instance(LinuxNative.gdk_display_get_default())) == "GdkWaylandDisplay";
        if (wayland && position is not null) throw new NotSupportedException("Wayland does not expose global popup coordinates.");
        var popup = new Popup(this, Prepare(menu, true, parent.Handle), parent.Handle, closed);
        popups.Add(popup);
        try
        {
            popup.Connect();
            LinuxMenuNative.gdk_window_get_origin(nativeWindow, out var originX, out var originY);
            int x, y;
            if (position is { } point)
            {
                var logical = DpiCoordinates.ToLogical(point, LinuxMenuNative.gtk_widget_get_scale_factor(parent.Handle));
                x = checked((int)Math.Round(logical.X, MidpointRounding.AwayFromZero)) - originX;
                y = checked((int)Math.Round(logical.Y, MidpointRounding.AwayFromZero)) - originY;
            }
            else
            {
                var device = LinuxMenuNative.gdk_seat_get_pointer(LinuxMenuNative.gdk_display_get_default_seat(LinuxNative.gdk_display_get_default()));
                LinuxMenuNative.gdk_window_get_device_position(nativeWindow, device, out x, out y, out _);
            }
            var rectangle = new LinuxMenuNative.Rectangle { X = x, Y = y, Width = 1, Height = 1 };
            LinuxNative.gtk_widget_show_all(popup.Menu.Widget);
            LinuxMenuNative.gtk_menu_popup_at_rect(popup.Menu.Widget, nativeWindow, ref rectangle, 1, 1, 0);
        }
        catch { popup.Dispose(); throw; }
    }
    public void Dispose()
    {
        if (applicationMenu is not null && ui is QueuedUiDispatcher pump) pump.TopLevelAdded = null;
        applicationMenu = null;
        foreach (var popup in popups.ToArray()) popup.Dispose();
        foreach (var window in live.Keys.ToArray()) Detach(window, false);
    }
    internal sealed class Projection { internal bool Disposed; }
    private sealed record Activation(LinuxMenuDriver Driver, long Id, MenuAction Action, bool? CheckState, MenuSnapshot Snapshot, nint Window,
        bool Enabled, CommandPath Path, Projection Projection)
    {
        public bool Restoring { get; set; }
    }

    private static bool IsCurrent(Activation state, bool requireProjection = true)
    {
        if ((requireProjection && state.Projection.Disposed) || !state.Enabled || state.Snapshot.Root is not { Released: false } root) return false;
        return state.Path.Matches(root, state.Action);
    }
    private sealed class Popup(LinuxMenuDriver owner, NativeMenu menu, nint parent, Action closed) : IDisposable
    {
        internal NativeMenu Menu { get; } = menu;
        private readonly nint window = LinuxNative.g_object_ref(parent);
        private nint root;
        private ulong deactivate, destroyed;
        internal unsafe void Connect()
        {
            root = GCHandle.ToIntPtr(GCHandle.Alloc(this));
            deactivate = LinuxNative.g_signal_connect_data(Menu.Widget, "deactivate", (nint)(delegate* unmanaged[Cdecl]<nint, nint, void>)&PopupDone, root, 0, 0);
            destroyed = LinuxNative.g_signal_connect_data(window, "destroy", (nint)(delegate* unmanaged[Cdecl]<nint, nint, void>)&PopupDone, root, 0, 0);
            if (deactivate == 0 || destroyed == 0) throw new InvalidOperationException("GTK rejected popup lifetime tracking.");
        }
        internal void CloseLater(nint source) { if (source == window) destroyed = 0; owner.ui.PostSystem(Dispose); }
        public void Dispose()
        {
            if (!owner.popups.Remove(this)) return;
            if (deactivate != 0) LinuxNative.g_signal_handler_disconnect(Menu.Widget, deactivate);
            if (destroyed != 0) LinuxNative.g_signal_handler_disconnect(window, destroyed);
            try { Menu.Dispose(); }
            finally
            {
                LinuxNative.g_object_unref(window);
                if (root != 0) GCHandle.FromIntPtr(root).Free();
                closed();
            }
        }
    }
    private void BringAllToFront(nint source)
    {
        var windows = ((QueuedUiDispatcher)ui).TopLevels!;
        foreach (var target in windows.OrderBy(item => item.Handle == source).ToArray())
        {
            if (!windows.Contains(target) || target.Platform != "gtk3") continue;
            var handle = target.Handle;
            if (LinuxMenuNative.gtk_widget_get_mapped(handle) == 0) continue;
            var native = LinuxMenuNative.gtk_widget_get_window(handle);
            if (native != 0 && (LinuxMenuNative.gdk_window_get_state(native) & 2) == 0)
                LinuxMenuNative.gdk_window_raise(native);
        }
    }
    private static void PerformAction(Activation state)
    {
        switch (state.Action)
        {
            case MenuAction.None: return;
            case MenuAction.BringAllToFront: state.Driver.BringAllToFront(state.Window); return;
            case MenuAction.Quit: state.Driver.requestStop!(); return;
            case MenuAction.About: state.Driver.ShowAbout(state.Snapshot, state.Id, state.Window); return;
            case MenuAction.Fullscreen:
                var window = LinuxMenuNative.gtk_widget_get_window(state.Window);
                if (window == 0) throw new InvalidOperationException("Fullscreen requires a realized GTK window.");
                if ((LinuxMenuNative.gdk_window_get_state(window) & 16) == 0) LinuxMenuNative.gtk_window_fullscreen(state.Window);
                else LinuxMenuNative.gtk_window_unfullscreen(state.Window);
                return;
            case MenuAction.Hide: LinuxMenuNative.gtk_widget_hide(state.Window); return;
            case MenuAction.Minimize: LinuxMenuNative.gtk_window_iconify(state.Window); return;
            case MenuAction.Maximize: LinuxMenuNative.gtk_window_maximize(state.Window); return;
            case MenuAction.Restore: LinuxMenuNative.gtk_window_deiconify(state.Window); LinuxMenuNative.gtk_window_unmaximize(state.Window); return;
            case MenuAction.CloseWindow: LinuxMenuNative.gtk_window_close(state.Window); return;
        }
        var focus = LinuxMenuNative.gtk_window_get_focus(state.Window);
        while (focus != 0)
        {
            if (LinuxMenuNative.g_type_check_instance_is_a(focus, LinuxMenuNative.webkit_web_view_get_type()) != 0)
            {
                LinuxMenuNative.webkit_web_view_execute_editing_command(focus, state.Action.ToString()); return;
            }
            focus = LinuxMenuNative.gtk_widget_get_parent(focus);
        }
    }
    private void ShowAbout(MenuSnapshot snapshot, long id, nint parent) => showAbout!(snapshot, id, parent);
    private sealed class Attachment(LinuxMenuDriver driver, nint window, nint content, nint box)
    {
        internal LinuxMenuDriver Driver { get; } = driver;
        internal nint Window { get; } = window;
        internal nint Content { get; } = content;
        internal nint Box { get; } = box;
        internal ulong Signal;
        internal NativeMenu? Menu;
        internal void ReleasePrepared()
        {
            LinuxNative.gtk_widget_destroy(Box);
            LinuxNative.g_object_unref(Box);
            if (Content != 0) LinuxNative.g_object_unref(Content);
        }
    }
    internal sealed class NativeMenu(nint widget, nint accelerators, Projection projection) : IDisposable
    {
        internal nint Widget { get; } = widget;
        internal nint Accelerators { get; } = accelerators;
        public void Dispose()
        {
            if (projection.Disposed) return;
            projection.Disposed = true;
            LinuxNative.gtk_widget_destroy(Widget); LinuxNative.g_object_unref(Widget); LinuxNative.g_object_unref(Accelerators);
        }
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Activated(nint widget, nint data)
    {
        using var scope = UiExecutionContext.Suppress();
        var state = (Activation)GCHandle.FromIntPtr(data).Target!;
        try
        {
            // GTK toggles first. Keep the old projection until the shared transaction commits.
            if (state.Restoring) return;
            if (state.CheckState is bool previous)
            {
                state.Restoring = true;
                try { LinuxNative.gtk_check_menu_item_set_active(widget, previous ? 1 : 0); }
                finally { state.Restoring = false; }
            }
            if (!IsCurrent(state) || LinuxAboutNative.gtk_widget_is_sensitive(widget) == 0) return;
            PerformAction(state);
            // Normal popup selection may retire its native projection before
            // queued application delivery. Its exact logical path must survive.
            state.Snapshot.Root!.Owner.ActivateOccurrence(state.Id, () => IsCurrent(state, false));
        }
        catch (Exception error) { try { state.Driver.ActionFailed?.Invoke(error); } catch { } }
    }
    internal Action<Exception>? ActionFailed { get; set; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void WindowGone(nint window, nint data)
    {
        using var scope = UiExecutionContext.Suppress();
        var state = (Attachment)GCHandle.FromIntPtr(data).Target!;
        try { state.Driver.Detach(window, true); } catch { }
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void ReleaseSignal(nint data, nint closure)
    { using var scope = UiExecutionContext.Suppress(); var root = GCHandle.FromIntPtr(data); if (root.Target is Activation { Window: not 0 } state) LinuxNative.g_object_unref(state.Window); root.Free(); }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void PopupDone(nint widget, nint data)
    { using var scope = UiExecutionContext.Suppress(); var popup = (Popup)GCHandle.FromIntPtr(data).Target!; try { popup.CloseLater(widget); } catch { popup.Dispose(); } }
}
internal static partial class LinuxMenuNative
{
    [StructLayout(LayoutKind.Sequential)] internal struct Rectangle { internal int X, Y, Width, Height; }
    [LibraryImport(LinuxNative.Gtk)] internal static partial void gtk_box_reorder_child(nint box, nint child, int position);
    [LibraryImport(LinuxNative.Gtk, StringMarshalling = StringMarshalling.Utf8)] internal static partial nint gtk_image_new_from_icon_name(string name, int size);
    [LibraryImport(LinuxNative.Gtk)] internal static partial nint gtk_image_new_from_pixbuf(nint pixbuf);
    [LibraryImport(LinuxNative.Gtk)] internal static partial void gtk_window_fullscreen(nint window);
    [LibraryImport(LinuxNative.Gtk)] internal static partial void gtk_window_unfullscreen(nint window);
    [LibraryImport("libgdk-3.so.0")] internal static partial void gdk_window_raise(nint window);
    [LibraryImport(LinuxNative.Gtk)] internal static partial int gtk_widget_get_mapped(nint widget);
    [LibraryImport("libgdk-3.so.0")] internal static partial uint gdk_window_get_state(nint window);
    [LibraryImport(LinuxNative.Gtk)] internal static partial nint gtk_widget_get_window(nint widget);
    [LibraryImport(LinuxNative.Gtk)] internal static partial int gtk_widget_get_scale_factor(nint widget);
    [LibraryImport(LinuxNative.Gtk)] internal static partial void gtk_menu_popup_at_rect(nint menu, nint window, ref Rectangle rectangle, int rectangleAnchor, int menuAnchor, nint ev);
    [LibraryImport("libgdk-3.so.0")] internal static partial int gdk_window_get_origin(nint window, out int x, out int y);
    [LibraryImport("libgdk-3.so.0")] internal static partial nint gdk_display_get_default_seat(nint display);
    [LibraryImport("libgdk-3.so.0")] internal static partial nint gdk_seat_get_pointer(nint seat);
    [LibraryImport("libgdk-3.so.0")] internal static partial nint gdk_window_get_device_position(nint window, nint device, out int x, out int y, out uint state);
    [LibraryImport(LinuxNative.Gtk)] internal static partial void gtk_window_iconify(nint window);
    [LibraryImport(LinuxNative.Gtk)] internal static partial void gtk_window_maximize(nint window);
    [LibraryImport(LinuxNative.Gtk)] internal static partial void gtk_window_deiconify(nint window);
    [LibraryImport(LinuxNative.Gtk)] internal static partial void gtk_window_unmaximize(nint window);
    [LibraryImport(LinuxNative.Gtk)] internal static partial void gtk_window_close(nint window);
    [LibraryImport(LinuxNative.Gtk)] internal static partial void gtk_widget_hide(nint widget);
    [LibraryImport(LinuxNative.Gtk)] internal static partial nint gtk_window_get_focus(nint window);
    [LibraryImport(LinuxNative.Gtk)] internal static partial nint gtk_widget_get_parent(nint widget);
    [LibraryImport("libgobject-2.0.so.0")] internal static partial int g_type_check_instance_is_a(nint instance, nuint type);
    [LibraryImport("libwebkit2gtk-4.1.so.0")] internal static partial nuint webkit_web_view_get_type();
    [LibraryImport("libwebkit2gtk-4.1.so.0", StringMarshalling = StringMarshalling.Utf8)] internal static partial void webkit_web_view_execute_editing_command(nint view, string command);
}
