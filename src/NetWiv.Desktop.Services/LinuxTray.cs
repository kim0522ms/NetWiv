using System.Runtime.InteropServices;

namespace NetWiv.Desktop.Services;

public sealed partial class LinuxDesktopServices
{
    public IDesktopTrayIcon CreateTrayIcon(TrayIconOptions options)
    {
        VerifyAccess();
        ArgumentNullException.ThrowIfNull(options);
        if (options.MenuPolicy != TrayMenuPolicy.ContextOnly) throw new NotSupportedException("AppIndicator supports only the host's default context-menu policy.");
        if (options.Tooltip.Length != 0) throw new NotSupportedException("AppIndicator does not expose portable tooltip text.");
        if (!LinuxTrayIcon.Available) throw new PlatformNotSupportedException("The supported Ayatana AppIndicator StatusNotifier ABI is unavailable.");
        var tray = new LinuxTrayIcon(this, options);
        trays.Add(tray);
        return tray;
    }
    public sealed class LinuxTrayIcon : IDesktopTrayIcon
    {
        private const string Library = "libayatana-appindicator3.so.1";
        private readonly LinuxDesktopServices owner;
        private readonly DirectoryInfo directory;
        private readonly List<string> images = [];
        private string? currentIcon;
        internal string IconDirectory => directory.FullName;
        private nint indicator;
        private LinuxMenuDriver.NativeMenu? menu;
        private LinuxMenuDriver.NativeMenu? preparedMenu;
        private MenuRoot? logicalMenu;
        private IDisposable? menuReference;
        private int revision;
        internal static bool Available
        {
            get { if (!NativeLibrary.TryLoad(Library, out var library)) return false; NativeLibrary.Free(library); return LinuxStatusNotifierIndicator.HasCompatibleAbi; }
        }
        /// <summary>AppIndicator supplies menu interaction; arbitrary pointer click events are unavailable.</summary>
        public event Action<TrayActivation>? Activated { add => throw new NotSupportedException("AppIndicator does not expose portable raw click events."); remove { } }
        internal LinuxTrayIcon(LinuxDesktopServices owner, TrayIconOptions options)
        {
            this.owner = owner;
            directory = Directory.CreateTempSubdirectory("netwiv-tray-");
            if (OperatingSystem.IsLinux()) File.SetUnixFileMode(directory.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            try
            {
                var path = options.Icon is { } icon ? Save(icon) : options.IconFile is { } file ? Save(owner.DecodeImage(File.ReadAllBytes(file))) : null;
                if (path is null) throw new ArgumentException("A tray icon requires RGBA pixels or an icon file.", nameof(options));
                indicator = LinuxStatusNotifierIndicator.Create("netwiv-" + Guid.NewGuid().ToString("N"), path);
                if (indicator == 0) throw new InvalidOperationException("AppIndicator creation failed.");
                currentIcon = path;
                Update("", options.Menu);
                if (menu is null)
                {
                    menu = owner.menuDriver.Prepare(new MenuSnapshot([], new Dictionary<Shortcut, long>()), true);
                    LinuxNative.gtk_widget_show_all(menu.Widget);
                    LinuxTrayNative.app_indicator_set_menu(indicator, menu.Widget);
                }
                SetVisible(true);
                owner.Menus.PreparingChange += PrepareGraph;
                owner.Menus.ChangeCommitted += CommitGraph;
                owner.Menus.ChangeAborted += AbortGraph;
            }
            catch { DisposeNative(); throw; }
        }
        public void Update(string tooltip, MenuRoot? value = null)
        {
            Verify();
            if (tooltip.Length != 0) throw new NotSupportedException("AppIndicator tooltip text is unavailable.");
            if (value is null && logicalMenu is not null) throw new NotSupportedException("AppIndicator cannot remove a menu from an existing indicator.");
            if (value is null) return;
            var next = owner.menuDriver.Prepare(owner.Menus.Build(value), true);
            IDisposable? reference = null;
            try
            {
                reference = owner.Menus.Retain(value);
                LinuxNative.gtk_widget_show_all(next.Widget);
                LinuxTrayNative.app_indicator_set_menu(indicator, next.Widget);
            }
            catch { next.Dispose(); reference?.Dispose(); throw; }
            var old = menu; var retired = menuReference;
            menu = next; logicalMenu = value; menuReference = reference;
            try { old?.Dispose(); } finally { retired?.Dispose(); }
        }
        public void SetVisible(bool visible) { Verify(); LinuxTrayNative.app_indicator_set_status(indicator, visible ? 1 : 0); }
        public TrayRectangle? GetRectangle() { Verify(); throw new NotSupportedException("AppIndicator does not expose a portable tray rectangle."); }
        public void SetIcon(PixelBuffer pixels)
        {
            Verify();
            var path = Save(pixels);
            LinuxTrayNative.app_indicator_set_icon_full(indicator, path, "NetWiv application icon");
            currentIcon = path;
        }
        public void SetIconFile(string? path)
        {
            Verify();
            if (path is null) throw new ArgumentNullException(nameof(path));
            SetIcon(owner.DecodeImage(File.ReadAllBytes(path)));
        }
        private string Save(PixelBuffer pixels)
        {
            // Bound asynchronous host generations, preserving the currently published icon even if encoding fails.
            while (images.Count >= 3)
            {
                var retired = images.First(candidate => candidate != currentIcon);
                File.Delete(retired); images.Remove(retired);
            }
            var path = Path.Combine(directory.FullName, (++revision).ToString(System.Globalization.CultureInfo.InvariantCulture) + ".png");
            images.Add(path);
            var pixbuf = CreatePixbuf(pixels);
            try { if (LinuxImageNative.gdk_pixbuf_savev(pixbuf, path, "png", 0, 0, out var error) == 0) throw LinuxNative.Error(error, "Tray icon encoding"); }
            finally { LinuxNative.g_object_unref(pixbuf); }
            return path;
        }
        private void Verify() { owner.VerifyAccess(); ObjectDisposedException.ThrowIf(indicator == 0, this); }
        private void PrepareGraph(Func<MenuRoot, MenuSnapshot> candidate)
        {
            if (logicalMenu is not null) preparedMenu = owner.menuDriver.Prepare(candidate(logicalMenu), true);
        }
        private void CommitGraph()
        {
            if (preparedMenu is null) return;
            LinuxNative.gtk_widget_show_all(preparedMenu.Widget);
            LinuxTrayNative.app_indicator_set_menu(indicator, preparedMenu.Widget);
            var old = menu; menu = preparedMenu; preparedMenu = null; old?.Dispose();
        }
        private void AbortGraph() { preparedMenu?.Dispose(); preparedMenu = null; }
        public void Dispose() { if (indicator == 0) return; owner.VerifyAccess(); DisposeNative(); owner.trays.Remove(this); }
        private void DisposeNative()
        {
            owner.Menus.PreparingChange -= PrepareGraph;
            owner.Menus.ChangeCommitted -= CommitGraph;
            owner.Menus.ChangeAborted -= AbortGraph;
            AbortGraph();
            if (indicator != 0) { LinuxTrayNative.app_indicator_set_status(indicator, 0); LinuxNative.g_object_unref(indicator); indicator = 0; }
            menu?.Dispose(); menu = null;
            menuReference?.Dispose(); menuReference = null;
            foreach (var image in images) File.Delete(image);
            images.Clear(); currentIcon = null;
            directory.Delete();
        }
    }
}
internal static partial class LinuxTrayNative
{
    [LibraryImport("libayatana-appindicator3.so.1", StringMarshalling = StringMarshalling.Utf8)] internal static partial nint app_indicator_new(string id, string icon, int category);
    [LibraryImport("libayatana-appindicator3.so.1")] internal static partial void app_indicator_set_status(nint indicator, int status);
    [LibraryImport("libayatana-appindicator3.so.1")] internal static partial void app_indicator_set_menu(nint indicator, nint menu);
    [LibraryImport("libayatana-appindicator3.so.1", StringMarshalling = StringMarshalling.Utf8)] internal static partial void app_indicator_set_icon_full(nint indicator, string icon, string description);
}
