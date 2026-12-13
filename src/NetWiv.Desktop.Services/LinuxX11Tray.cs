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
        private ulong press, release;
        private TrayMenuPolicy policy;
        private bool visible;
        private int generation;
        private readonly HashSet<nint> pendingEvents = [];
        private MenuRoot? logicalMenu;
        private IDisposable? reference;
        private LinuxMenuDriver.NativeMenu? menu, prepared;
        public event Action<TrayActivation>? Activated;
        public event Action<TrayPointerEvent>? PointerEvent;
        public TrayInteractionCapabilities InteractionCapabilities { get; } = new(true, false, false, true, true);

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
                press = LinuxNative.g_signal_connect_data(icon, "button-press-event", callback, GCHandle.ToIntPtr(root), 0, 0);
                release = LinuxNative.g_signal_connect_data(icon, "button-release-event", callback, GCHandle.ToIntPtr(root), 0, 0);
                if (press == 0 || release == 0) throw new InvalidOperationException("GTK rejected status icon signals.");
                owner.Menus.PreparingChange += Prepare;
                owner.Menus.ChangeCommitted += Commit;
                owner.Menus.ChangeAborted += Abort;
                SetVisible(true);
            }
            catch { Dispose(); throw; }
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
            if (visible != value) generation++;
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
                var revision = tray.generation;
                var copy = X11TrayNative.gdk_event_copy(ev);
                tray.pendingEvents.Add(copy);
                try
                {
                    tray.owner.dispatcher.Post(() =>
                    {
                        if (!tray.pendingEvents.Remove(copy)) return;
                        try { tray.Deliver(pointer, revision, copy); }
                        finally { X11TrayNative.gdk_event_free(copy); }
                    });
                }
                catch { if (tray.pendingEvents.Remove(copy)) X11TrayNative.gdk_event_free(copy); throw; }
            }
            catch (Exception error) { try { tray.owner.Menus.ReportActionFailure(error); } catch { } }
            return 1;
        }

        private void Deliver(TrayPointerEvent pointer, int revision, nint trigger)
        {
            if (icon == 0 || revision != generation) return;
            PointerEvent?.Invoke(pointer);
            if (icon == 0 || revision != generation) return;
            if (pointer.Kind == TrayPointerEventKind.DoubleClick) { Activated?.Invoke(TrayActivation.DoubleClick); return; }
            if (pointer.State != TrayPointerButtonState.Released || pointer.Button == TrayPointerButton.Middle) return;
            var context = pointer.Button == TrayPointerButton.Right;
            Activated?.Invoke(context ? TrayActivation.RightClick : TrayActivation.LeftClick);
            if (icon == 0 || revision != generation) return;
            if (context) PointerEvent?.Invoke(pointer with { Kind = TrayPointerEventKind.ContextMenu });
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
            if (press != 0) LinuxNative.g_signal_handler_disconnect(icon, press);
            if (release != 0) LinuxNative.g_signal_handler_disconnect(icon, release);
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
    [LibraryImport(Gdk)] internal static partial nint gdk_get_default_root_window();
    [LibraryImport(Gdk)] internal static partial int gdk_window_get_scale_factor(nint window);
    [LibraryImport(Gdk)] internal static partial nint gdk_event_copy(nint ev);
    [LibraryImport(Gdk)] internal static partial void gdk_event_free(nint ev);
    [LibraryImport(Gdk)] internal static partial int gdk_event_get_event_type(nint ev);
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
