using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NetWiv.Desktop.Services;

public sealed partial class LinuxDesktopServices
{
    /// <summary>True only for an X11 display with an active XEmbed tray selection owner.</summary>
    public bool IsX11TrayAvailable
    {
        get
        {
            VerifyAccess();
            if (DisplayBackend != "GdkX11Display") return false;
            var display = X11TrayNative.gdk_x11_display_get_xdisplay(LinuxNative.gdk_display_get_default());
            var selection = X11TrayNative.XInternAtom(display, "_NET_SYSTEM_TRAY_S" + X11TrayNative.XDefaultScreen(display), 1);
            return selection != 0 && X11TrayNative.XGetSelectionOwner(display, selection) != 0;
        }
    }

    /// <summary>Explicit XEmbed backend. CreateTrayIcon always uses StatusNotifier.</summary>
    public IInteractiveDesktopTrayIcon CreateX11TrayIcon(TrayIconOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!IsX11TrayAvailable) throw new PlatformNotSupportedException("An X11 desktop panel with an XEmbed tray is required.");
        var tray = new X11Tray(this, options);
        trays.Add(tray);
        return tray;
    }

    private sealed class X11Tray : IInteractiveDesktopTrayIcon
    {
        private readonly LinuxDesktopServices owner;
        private nint icon;
        private GCHandle root;
        private readonly List<(nint Target, ulong Id)> signals = [];
        private nint plug;
        private bool inside;
        private int trackingGeneration;
        private Motion? motion;
        private sealed class Motion(TrayPointerEvent value, int revision)
        {
            internal TrayPointerEvent Value = value;
            internal readonly int Revision = revision;
        }
        private TrayMenuPolicy policy;
        private bool visible;
        private int generation;
        private readonly HashSet<nint> pendingEvents = [];
        private MenuRoot? logicalMenu;
        private IDisposable? reference;
        private LinuxMenuDriver.NativeMenu? menu, prepared;
        public event Action<TrayActivation>? Activated;
        public event Action<TrayPointerEvent>? PointerEvent;
        public TrayInteractionCapabilities InteractionCapabilities { get; private set; } = new(true, false, true, true, true);

        internal unsafe X11Tray(LinuxDesktopServices owner, TrayIconOptions options)
        {
            this.owner = owner;
            icon = X11TrayNative.gtk_status_icon_new();
            if (icon == 0) throw new InvalidOperationException("Could not create a GTK status icon.");
            try
            {
                SetMenuPolicy(options.MenuPolicy);
                if (options.Icon is { } image) SetIcon(image);
                else SetIconFile(options.IconFile);
                Update(options.Tooltip, options.Menu);
                root = GCHandle.Alloc(this);
                var callback = (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, int>)&Button;
                Connect(icon, "button-press-event", callback);
                Connect(icon, "button-release-event", callback);
                Connect(icon, "activate", (nint)(delegate* unmanaged[Cdecl]<nint, nint, void>)&Activate);
                Connect(icon, "popup-menu", (nint)(delegate* unmanaged[Cdecl]<nint, uint, uint, nint, void>)&Popup);
                Connect(icon, "notify::embedded", (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, void>)&EmbeddedChanged);
                // The same GtkPlug survives unrealize/realize when the panel restarts.
                var widget = FindPlug(icon);
                if (widget != 0)
                {
                    plug = LinuxNative.g_object_ref(widget);
                    const int motionAndCrossings = 4 | 4096 | 8192;
                    X11TrayNative.gtk_widget_add_events(plug, motionAndCrossings);
                    Connect(plug, "event", (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, int>)&Track);
                    InteractionCapabilities = InteractionCapabilities with { PointerTracking = true };
                }
                owner.Menus.PreparingChange += Prepare;
                owner.Menus.ChangeCommitted += Commit;
                owner.Menus.ChangeAborted += Abort;
                SetVisible(true);
            }
            catch { Dispose(); throw; }
        }

        private void Connect(nint target, string signal, nint callback)
        {
            var id = LinuxNative.g_signal_connect_data(target, signal, callback, GCHandle.ToIntPtr(root), 0, 0);
            if (id == 0) throw new InvalidOperationException("GTK rejected a tray signal.");
            signals.Add((target, id));
        }

        private static nint FindPlug(nint icon)
        {
            var id = X11TrayNative.gtk_status_icon_get_x11_window_id(icon);
            if (id == 0) return 0;
            var native = X11TrayNative.gdk_x11_window_lookup_for_display(LinuxNative.gdk_display_get_default(), id);
            if (native == 0) return 0;
            var list = X11TrayNative.gtk_window_list_toplevels();
            try
            {
                for (var entry = list; entry != 0; entry = Marshal.ReadIntPtr(entry, IntPtr.Size))
                {
                    var widget = Marshal.ReadIntPtr(entry);
                    if (LinuxMenuNative.gtk_widget_get_window(widget) == native &&
                        LinuxMenuNative.g_type_check_instance_is_a(widget, X11TrayNative.gtk_plug_get_type()) != 0)
                        return widget;
                }
                return 0;
            }
            finally { X11TrayNative.g_list_free(list); }
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void EmbeddedChanged(nint sender, nint property, nint data) =>
            ((X11Tray)GCHandle.FromIntPtr(data).Target!).Invalidate();

        private void Invalidate()
        {
            generation++;
            trackingGeneration++;
            motion = null;
            inside = false;
        }

        private void Verify() { owner.VerifyAccess(); ObjectDisposedException.ThrowIf(icon == 0, this); }

        public void SetMenuPolicy(TrayMenuPolicy value)
        {
            Verify();
            if (!Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(nameof(value));
            if (policy != value) generation++;
            policy = value;
        }

        public void SetIconFile(string? path)
        {
            Verify();
            ArgumentException.ThrowIfNullOrEmpty(path);
            SetIcon(owner.DecodeImage(File.ReadAllBytes(path)));
        }

        public void SetIcon(PixelBuffer pixels)
        {
            Verify();
            var image = CreatePixbuf(pixels);
            try { X11TrayNative.gtk_status_icon_set_from_pixbuf(icon, image); }
            finally { LinuxNative.g_object_unref(image); }
        }

        public void SetVisible(bool value)
        {
            Verify();
            if (visible != value) Invalidate();
            visible = value;
            X11TrayNative.gtk_status_icon_set_visible(icon, visible ? 1 : 0);
            if (!visible && menu is not null) X11TrayNative.gtk_menu_popdown(menu.Widget);
        }

        public TrayRectangle? GetRectangle()
        {
            Verify();
            if (!visible || X11TrayNative.gtk_status_icon_is_embedded(icon) == 0 ||
                X11TrayNative.gtk_status_icon_get_geometry(icon, out _, out var area, out _) == 0 ||
                area.Width <= 0 || area.Height <= 0) return null;
            var scale = X11TrayNative.gdk_window_get_scale_factor(X11TrayNative.gdk_get_default_root_window());
            return new(new(area.X * scale, area.Y * scale), new(area.Width * scale, area.Height * scale));
        }

        public void Update(string tooltip, MenuRoot? value = null)
        {
            Verify();
            ArgumentNullException.ThrowIfNull(tooltip);
            if (tooltip.Contains('\0')) throw new ArgumentException("Invalid tooltip.", nameof(tooltip));
            var next = value is null ? null : owner.menuDriver.Prepare(owner.Menus.Build(value), true);
            IDisposable? pin = null;
            try
            {
                if (value is not null) pin = owner.Menus.Retain(value);
                X11TrayNative.gtk_status_icon_set_tooltip_text(icon, tooltip.Length == 0 ? null : tooltip);
            }
            catch { next?.Dispose(); pin?.Dispose(); throw; }
            generation++;
            var retired = reference;
            reference = pin;
            logicalMenu = value;
            try { Replace(next); } finally { retired?.Dispose(); }
        }

        private void Prepare(Func<MenuRoot, MenuSnapshot> candidate)
        {
            if (logicalMenu is not null) prepared = owner.menuDriver.Prepare(candidate(logicalMenu), true);
        }
        private void Commit() { if (prepared is { } next) { prepared = null; Replace(next); } }
        private void Abort() { prepared?.Dispose(); prepared = null; }
        private void Replace(LinuxMenuDriver.NativeMenu? next)
        {
            var old = menu;
            menu = next;
            old?.Dispose();
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int Button(nint sender, nint ev, nint data)
        {
            using var scope = UiExecutionContext.Suppress();
            var tray = (X11Tray)GCHandle.FromIntPtr(data).Target!;
            try
            {
                if (sender != tray.icon || !tray.visible || X11TrayNative.gdk_event_get_button(ev, out var button) == 0 ||
                    button is < 1 or > 3 || X11TrayNative.gdk_event_get_root_coords(ev, out var x, out var y) == 0) return 0;
                var type = X11TrayNative.gdk_event_get_event_type(ev);
                var scale = X11TrayNative.gdk_window_get_scale_factor(X11TrayNative.gdk_get_default_root_window());
                var point = new PhysicalPoint(checked((int)Math.Round(x * scale)), checked((int)Math.Round(y * scale)));
                var pointer = new TrayPointerEvent(type == 5 ? TrayPointerEventKind.DoubleClick : TrayPointerEventKind.Click,
                    point, tray.GetRectangle(), button switch { 1 => TrayPointerButton.Left, 2 => TrayPointerButton.Middle, _ => TrayPointerButton.Right },
                    type == 7 ? TrayPointerButtonState.Released : TrayPointerButtonState.Pressed);
                tray.Queue(pointer, X11TrayNative.gdk_event_copy(ev));
            }
            catch (Exception error) { try { tray.owner.Menus.ReportActionFailure(error); } catch { } }
            return 1;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void Activate(nint sender, nint data) => Keyboard(sender, data, TrayPointerEventKind.KeyboardActivate);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void Popup(nint sender, uint button, uint time, nint data)
        {
            if (button == 0) Keyboard(sender, data, TrayPointerEventKind.ContextMenu);
        }

        private static void Keyboard(nint sender, nint data, TrayPointerEventKind kind)
        {
            using var scope = UiExecutionContext.Suppress();
            var tray = (X11Tray)GCHandle.FromIntPtr(data).Target!;
            var trigger = X11TrayNative.gtk_get_current_event();
            if (trigger == 0) return;
            try
            {
                // GTK emits activate for pointer actions as well. Only a GDK_KEY_PRESS
                // that triggered this exact status icon's signal is keyboard activation.
                if (sender != tray.icon || X11TrayNative.gdk_event_get_event_type(trigger) != 8 ||
                    tray.GetRectangle() is not { } bounds) return;
                var center = new PhysicalPoint(bounds.Position.X + bounds.Size.Width / 2, bounds.Position.Y + bounds.Size.Height / 2);
                var owned = trigger;
                trigger = 0;
                tray.Queue(new(kind, center, bounds), owned);
            }
            catch (Exception error) { try { tray.owner.Menus.ReportActionFailure(error); } catch { } }
            finally { if (trigger != 0) X11TrayNative.gdk_event_free(trigger); }
        }

        private void Queue(TrayPointerEvent pointer, nint copy)
        {
            var revision = generation;
            motion = null;
            pendingEvents.Add(copy);
            try
            {
                owner.dispatcher.Post(() =>
                {
                    if (!pendingEvents.Remove(copy)) return;
                    try { Deliver(pointer, revision, copy); }
                    finally { X11TrayNative.gdk_event_free(copy); }
                });
            }
            catch { if (pendingEvents.Remove(copy)) X11TrayNative.gdk_event_free(copy); throw; }
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int Track(nint sender, nint ev, nint data)
        {
            using var scope = UiExecutionContext.Suppress();
            var tray = (X11Tray)GCHandle.FromIntPtr(data).Target!;
            try
            {
                const int move = 3, enter = 10, leave = 11;
                var type = X11TrayNative.gdk_event_get_event_type(ev);
                if (sender != tray.plug || type is not (move or enter or leave) || tray.GetRectangle() is not { } bounds ||
                    X11TrayNative.gdk_event_get_coords(ev, out var x, out var y) == 0) return 0;
                // GDK may synthesize crossings with a stale top-level origin after XEmbed
                // reparenting. Translate widget-local coordinates using the live icon bounds.
                var scale = X11TrayNative.gdk_window_get_scale_factor(LinuxMenuNative.gtk_widget_get_window(sender));
                var point = new PhysicalPoint(checked(bounds.Position.X + (int)Math.Round(x * scale)),
                    checked(bounds.Position.Y + (int)Math.Round(y * scale)));
                // Button grabs generate crossing pairs even when the pointer stays on the icon.
                var inside = point.X >= bounds.Position.X && point.X < bounds.Position.X + bounds.Size.Width &&
                    point.Y >= bounds.Position.Y && point.Y < bounds.Position.Y + bounds.Size.Height;
                if (inside != tray.inside)
                {
                    tray.inside = inside;
                    tray.motion = null;
                    var revision = tray.trackingGeneration;
                    tray.owner.dispatcher.Post(() =>
                    {
                        if (tray.trackingGeneration == revision) tray.PointerEvent?.Invoke(new(
                            inside ? TrayPointerEventKind.Enter : TrayPointerEventKind.Leave, point, bounds));
                    });
                }
                if (inside && type == move) tray.QueueMotion(new(TrayPointerEventKind.Move, point, bounds));
            }
            catch (Exception error) { try { tray.owner.Menus.ReportActionFailure(error); } catch { } }
            return 0;
        }

        private void QueueMotion(TrayPointerEvent pointer)
        {
            if (motion is { } batch && batch.Revision == trackingGeneration) { batch.Value = pointer; return; }
            var current = motion = new Motion(pointer, trackingGeneration);
            try
            {
                owner.dispatcher.Post(() =>
                {
                    if (ReferenceEquals(current, motion)) motion = null;
                    if (trackingGeneration == current.Revision) PointerEvent?.Invoke(current.Value);
                });
            }
            catch { motion = null; throw; }
        }

        private void Deliver(TrayPointerEvent pointer, int revision, nint trigger)
        {
            if (icon == 0 || revision != generation) return;
            PointerEvent?.Invoke(pointer);
            if (icon == 0 || revision != generation) return;
            if (pointer.Kind == TrayPointerEventKind.DoubleClick) { Activated?.Invoke(TrayActivation.DoubleClick); return; }
            var keyboard = pointer.Kind is TrayPointerEventKind.KeyboardActivate or TrayPointerEventKind.ContextMenu;
            if (!keyboard && (pointer.State != TrayPointerButtonState.Released || pointer.Button == TrayPointerButton.Middle)) return;
            var context = pointer.Button == TrayPointerButton.Right || pointer.Kind == TrayPointerEventKind.ContextMenu;
            Activated?.Invoke(context ? TrayActivation.RightClick : TrayActivation.LeftClick);
            if (icon == 0 || revision != generation) return;
            if (context && !keyboard) PointerEvent?.Invoke(pointer with { Kind = TrayPointerEventKind.ContextMenu });
            if (icon == 0 || revision != generation || menu is null || policy == TrayMenuPolicy.None ||
                !context && policy != TrayMenuPolicy.PrimaryAndContext) return;
            if (X11TrayNative.gtk_status_icon_get_geometry(icon, out _, out var area, out _) == 0) return;
            LinuxNative.gtk_widget_show_all(menu.Widget);
            LinuxMenuNative.gtk_menu_popup_at_rect(menu.Widget, X11TrayNative.gdk_get_default_root_window(), ref area, 7, 1, trigger);
        }

        public void Dispose()
        {
            if (icon == 0) return;
            owner.VerifyAccess();
            owner.Menus.PreparingChange -= Prepare;
            owner.Menus.ChangeCommitted -= Commit;
            owner.Menus.ChangeAborted -= Abort;
            Invalidate();
            foreach (var signal in signals) LinuxNative.g_signal_handler_disconnect(signal.Target, signal.Id);
            signals.Clear();
            if (plug != 0) { LinuxNative.g_object_unref(plug); plug = 0; }
            if (root.IsAllocated) root.Free();
            foreach (var copy in pendingEvents) X11TrayNative.gdk_event_free(copy);
            pendingEvents.Clear();
            X11TrayNative.gtk_status_icon_set_visible(icon, 0);
            LinuxNative.g_object_unref(icon);
            icon = 0;
            Abort();
            Replace(null);
            reference?.Dispose();
            owner.trays.Remove(this);
        }
    }
}

internal static partial class X11TrayNative
{
    private const string Gdk = "libgdk-3.so.0", X11 = "libX11.so.6";
    [LibraryImport(Gdk)] internal static partial nint gdk_x11_display_get_xdisplay(nint display);
    [LibraryImport(X11)] internal static partial int XDefaultScreen(nint display);
    [LibraryImport(X11, StringMarshalling = StringMarshalling.Utf8)] internal static partial nuint XInternAtom(nint display, string name, int onlyIfExists);
    [LibraryImport(X11)] internal static partial nuint XGetSelectionOwner(nint display, nuint atom);
    [LibraryImport(Gdk)] internal static partial nint gdk_x11_window_lookup_for_display(nint display, nuint id);
    [LibraryImport(LinuxNative.Gtk)] internal static partial uint gtk_status_icon_get_x11_window_id(nint icon);
    [LibraryImport(LinuxNative.Gtk)] internal static partial nint gtk_window_list_toplevels();
    [LibraryImport(LinuxNative.Gtk)] internal static partial nuint gtk_plug_get_type();
    [LibraryImport(LinuxNative.Gtk)] internal static partial void gtk_widget_add_events(nint widget, int mask);
    [LibraryImport(LinuxNative.Gtk)] internal static partial nint gtk_get_current_event();
    [LibraryImport(LinuxNative.Glib)] internal static partial void g_list_free(nint list);
    [LibraryImport(Gdk)] internal static partial nint gdk_get_default_root_window();
    [LibraryImport(Gdk)] internal static partial int gdk_window_get_scale_factor(nint window);
    [LibraryImport(Gdk)] internal static partial nint gdk_event_copy(nint ev);
    [LibraryImport(Gdk)] internal static partial void gdk_event_free(nint ev);
    [LibraryImport(Gdk)] internal static partial int gdk_event_get_event_type(nint ev);
    [LibraryImport(Gdk)] internal static partial int gdk_event_get_coords(nint ev, out double x, out double y);
    [LibraryImport(Gdk)] internal static partial int gdk_event_get_root_coords(nint ev, out double x, out double y);
    [LibraryImport(Gdk)] internal static partial int gdk_event_get_button(nint ev, out uint button);
    [LibraryImport(LinuxNative.Gtk)] internal static partial nint gtk_status_icon_new();
    [LibraryImport(LinuxNative.Gtk)] internal static partial int gtk_status_icon_is_embedded(nint icon);
    [LibraryImport(LinuxNative.Gtk)] internal static partial void gtk_status_icon_set_visible(nint icon, int visible);
    [LibraryImport(LinuxNative.Gtk)] internal static partial void gtk_status_icon_set_from_pixbuf(nint icon, nint image);
    [LibraryImport(LinuxNative.Gtk, StringMarshalling = StringMarshalling.Utf8)] internal static partial void gtk_status_icon_set_tooltip_text(nint icon, string? text);
    [LibraryImport(LinuxNative.Gtk)] internal static partial int gtk_status_icon_get_geometry(nint icon, out nint screen, out LinuxMenuNative.Rectangle area, out int orientation);
    [LibraryImport(LinuxNative.Gtk)] internal static partial void gtk_menu_popdown(nint menu);
}
