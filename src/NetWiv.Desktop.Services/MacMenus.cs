using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NetWiv.Desktop.Services;

internal sealed unsafe class MacMenuDriver : IMenuDriver, IMenuActionDriver, IMenuPopupDriver, IApplicationMenuDriver
{
    private static readonly MenuOwnerRegistry Owners = new();
    private readonly IUiDispatcher dispatcher;
    private readonly GCHandle root;
    private readonly nint sink;
    private List<Attachment> attachments = [];
    private Exception? callbackError;
    private bool disposed;
    private readonly Dictionary<nint, MenuSnapshot> aboutSources = [];
    private readonly Dictionary<ulong, IDisposable> aboutLeases = [];
    internal Func<MenuSnapshot, long, IDisposable>? RetainAbout { get; set; }
    private bool AcceptsEvents => !disposed && dispatcher is not QueuedUiDispatcher { IsAdmissionOpen: false };
    internal MacMenuDriver(IUiDispatcher dispatcher)
    {
        this.dispatcher = dispatcher;
        root = GCHandle.Alloc(this);
        sink = MacServiceNative.Create(&Action, null, null, GCHandle.ToIntPtr(root));
        if (sink == 0) { root.Free(); throw new InvalidOperationException("AppKit menu forwarding initialization failed."); }
        if (MacServiceNative.AboutSet(sink, &About) == 0)
        {
            MacServiceNative.Release(sink); root.Free();
            throw new InvalidOperationException("AppKit About forwarding initialization failed.");
        }
    }
    public Action<long>? Activate { get; set; }
    public Action<nint>? WindowDestroyed { get; set; }
    public IReadOnlySet<MenuAction> SupportedActions { get; } = Enum.GetValues<MenuAction>().ToHashSet();

    public void Replace(IReadOnlyList<MenuAttachmentSnapshot> desired)
    {
        if (callbackError is { } error) throw new InvalidOperationException("An AppKit menu callback failed.", error);
        foreach (var attachment in desired)
            if (attachment.Placement == MenuPlacement.Application ? attachment.Window != 0 : attachment.Window == 0 || attachment.Platform != "macos")
                throw new ArgumentException("An AppKit menu requires an application slot or a macOS window.", nameof(desired));
        var requested = desired.Select(attachment => attachment.Window).ToArray();
        var added = Owners.Acquire(this, requested);
        var replacements = new List<Attachment>();
        try
        {
            foreach (var attachment in desired)
            {
                var menu = Build(attachment.Menu, allowServices: true);
                var native = MacServiceNative.MenuAttach(sink, attachment.Window, menu.Handle);
                if (native == 0) { menu.Dispose(); throw new InvalidOperationException("AppKit menu attachment failed."); }
                replacements.Add(new Attachment(attachment.Window, native, menu, attachment.Placement));
            }
            foreach (var replacement in replacements.OrderByDescending(attachment => attachment.Placement))
                Check(MacServiceNative.MenuActivate(replacement.Native), "AppKit menu activation");
        }
        catch
        {
            try
            {
                foreach (var replacement in replacements) replacement.Dispose();
                RefreshActiveMenus();
            }
            finally { Owners.Release(this, added); }
            throw;
        }
        var retired = attachments;
        attachments = replacements;
        try { foreach (var previous in retired) previous.Dispose(); }
        finally { Owners.Release(this, retired.Select(attachment => attachment.Window).Except(requested).ToArray()); }
        RefreshActiveMenus();
    }

    private static void RefreshActiveMenus()
    {
        foreach (var attachment in Owners.CurrentOwners.Cast<MacMenuDriver>().Where(owner => !owner.disposed)
                     .SelectMany(owner => owner.attachments).OrderByDescending(attachment => attachment.Placement))
            Check(MacServiceNative.MenuActivate(attachment.Native), "AppKit menu activation");
    }
    public void ShowPopup(MenuSnapshot menu, INativeWindowHandle parent, PhysicalPoint? position, Action closed)
    {
        try
        {
            if (parent.Platform != "macos") throw new ArgumentException("An AppKit popup requires a macOS parent.", nameof(parent));
            using var native = Build(menu);
            Check(MacServiceNative.MenuPopup(native.Handle, parent.Handle, position.HasValue ? 1 : 0,
                position?.X ?? 0, position?.Y ?? 0), "AppKit popup menu");
        }
        finally { closed(); }
    }

    internal NativeMenu Build(MenuSnapshot snapshot, bool allowServices = false)
    {
        ValidateServices(snapshot.Items, allowServices);
        var normalized = new Dictionary<Shortcut, long>();
        foreach (var (shortcut, id) in snapshot.Shortcuts)
        {
            var effective = MacShortcuts.Normalize(shortcut);
            if (normalized.TryGetValue(effective, out var other) && other != id)
                throw new InvalidOperationException("Two menu items resolve to the same macOS shortcut.");
            normalized[effective] = id;
        }
        var result = new NativeMenu(this);
        try { result.Handle = BuildLevel(snapshot.Items, result, "", snapshot); return result; }
        catch { result.Dispose(); throw; }
    }

    internal static void ValidateServices(IReadOnlyList<MenuEntry> entries, bool allowServices)
    {
        var count = 0;
        void Visit(IReadOnlyList<MenuEntry> children)
        {
            foreach (var entry in children)
            {
                if (entry.Options.Action == MenuAction.Services) count++;
                Visit(entry.Children);
            }
        }
        Visit(entries);
        if (count > 1) throw new InvalidOperationException("An AppKit main menu can contain one Services menu.");
        if (count != 0 && !allowServices) throw new NotSupportedException("The AppKit Services role requires a window or application main menu.");
    }

    internal static string? AboutCredits(AboutMetadata metadata)
    {
        var sections = new List<string>();
        if (metadata.Comments is { } comments) sections.Add(comments);
        if (metadata.Authors.Count != 0) sections.Add("Authors: " + string.Join(", ", metadata.Authors));
        if (metadata.Copyright is { } copyright) sections.Add(copyright);
        if (metadata.License is { } license) sections.Add("License: " + license);
        if (metadata.Credits is { } credits) sections.Add(credits);
        if (metadata.Website is null && metadata.WebsiteLabel is { } label) sections.Add(label);
        return sections.Count == 0 ? null : string.Join("\n\n", sections);
    }

    private nint BuildLevel(IReadOnlyList<MenuEntry> entries, NativeMenu owner, string title, MenuSnapshot snapshot)
    {
        var menu = MacServiceNative.MenuCreate(title);
        if (menu == 0) throw new InvalidOperationException("AppKit menu creation failed.");
        owner.Menus.Add(menu);
        foreach (var entry in entries)
        {
            var key = entry.Options.Shortcut is { } shortcut ? MacShortcuts.MenuKey(shortcut.Key) : "";
            var modifiers = entry.Options.Shortcut is { } combination ? MacShortcuts.MenuModifiers(combination) : 0;
            var item = MacServiceNative.MenuItemCreate(sink, entry.Id, entry.Options.Text, entry.Options.Enabled ? 1 : 0,
                entry.Options.Checked ? 1 : 0, entry.Separator ? 1 : 0, key, modifiers, (int)entry.Options.Action);
            if (item == 0) throw new InvalidOperationException("AppKit menu item creation failed.");
            owner.Items.Add(item);
            if (entry.Options.Action == MenuAction.About) aboutSources.Add(item, snapshot);
            if (entry.Options.About is { } about)
            {
                about.Validate();
                var pixels = about.Icon is { } aboutIcon ? aboutIcon.Pixels.Span : ReadOnlySpan<byte>.Empty;
                fixed (byte* data = pixels)
                    Check(MacServiceNative.MenuItemAbout(item, about.Name, about.Version, about.ShortVersion,
                        AboutCredits(about), about.Website, about.WebsiteLabel, data,
                        about.Icon?.Width ?? 0, about.Icon?.Height ?? 0), "AppKit About metadata");
            }
            if (entry.Options.Icon is { } icon)
                fixed (byte* pixels = icon.Pixels.Span)
                    Check(MacServiceNative.MenuItemImage(item, pixels, icon.Width, icon.Height), "AppKit menu image");
            var submenu = entry.Submenu ? BuildLevel(entry.Children, owner, entry.Options.Text, snapshot) : 0;
            Check(MacServiceNative.MenuAppend(menu, item, submenu), "AppKit menu composition");
        }
        return menu;
    }

    internal static void Check(int success, string operation)
    {
        if (success == 0) throw new InvalidOperationException(operation + " failed.");
    }

    internal void CloseAbout() => Check(MacServiceNative.AboutCancel(sink, 0), "AppKit About cancellation");

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int About(nint context, nint item, long identifier, ulong operation, int phase)
    {
        using var scope = UiExecutionContext.Suppress();
        var driver = (MacMenuDriver)GCHandle.FromIntPtr(context).Target!;
        try
        {
            if (phase == 0)
            {
                if (driver.aboutLeases.Remove(operation, out var retained)) retained.Dispose();
                return 1;
            }
            if (phase != 1 || !driver.AcceptsEvents || driver.RetainAbout is null || !driver.aboutSources.TryGetValue(item, out var snapshot)) return 0;
            var lease = driver.RetainAbout(snapshot, identifier);
            try { driver.aboutLeases.Add(operation, lease); }
            catch { lease.Dispose(); throw; }
            return 1;
        }
        catch (Exception error) { driver.callbackError = error; return 0; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Action(nint context, long identifier, int detail)
    {
        using var scope = UiExecutionContext.Suppress();
        var driver = (MacMenuDriver)GCHandle.FromIntPtr(context).Target!;
        try
        {
            if (driver.disposed) return;
            if (identifier == 0) driver.dispatcher.PostSystem(RefreshActiveMenus);
            else if (identifier > 0)
            {
                if (driver.AcceptsEvents) driver.Activate?.Invoke(identifier);
            }
            else
            {
                var window = (nint)(-identifier);
                var captured = driver.attachments.Where(attachment => attachment.Window == window).ToArray();
                driver.dispatcher.PostSystem(() =>
                {
                    if (driver.disposed) return;
                    var closed = RemoveCaptured(driver.attachments, captured);
                    if (closed.Length == 0) return;
                    try { foreach (var attachment in closed) attachment.Dispose(); }
                    finally { Owners.Release(driver, [window]); }
                    RefreshActiveMenus();
                    driver.WindowDestroyed?.Invoke(window);
                });
            }
        }
        catch (InvalidOperationException) when (!driver.AcceptsEvents) { }
        catch (Exception error) { driver.callbackError = error; }
    }

    internal static Attachment[] RemoveCaptured(List<Attachment> current, IReadOnlyList<Attachment> captured)
    {
        var removed = new List<Attachment>();
        foreach (var attachment in captured)
        {
            var index = current.FindIndex(candidate => ReferenceEquals(candidate, attachment));
            if (index < 0) continue;
            current.RemoveAt(index); removed.Add(attachment);
        }
        return removed.ToArray();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { foreach (var attachment in attachments) attachment.Dispose(); }
        finally
        {
            Owners.Release(this, attachments.Select(attachment => attachment.Window).ToArray());
            attachments.Clear();
            try { RefreshActiveMenus(); }
            finally
            {
                MacServiceNative.Release(sink);
                foreach (var lease in aboutLeases.Values) lease.Dispose();
                aboutLeases.Clear(); aboutSources.Clear(); root.Free();
            }
        }
    }

    internal sealed record Attachment(nint Window, nint Native, NativeMenu Menu, MenuPlacement Placement) : IDisposable
    {
        public void Dispose()
        {
            try { Check(MacServiceNative.MenuDetach(Native), "AppKit menu detachment and Services restoration"); }
            finally { Menu.Dispose(); }
        }
    }

    internal sealed class NativeMenu(MacMenuDriver? driver = null) : IDisposable
    {
        internal nint Handle;
        internal readonly List<nint> Items = [];
        internal readonly List<nint> Menus = [];
        public void Dispose()
        {
            foreach (var item in Items) { driver?.aboutSources.Remove(item); MacServiceNative.MenuItemRelease(item); }
            foreach (var menu in Menus) MacServiceNative.MenuRelease(menu);
            Items.Clear(); Menus.Clear(); Handle = 0;
        }
    }
}
