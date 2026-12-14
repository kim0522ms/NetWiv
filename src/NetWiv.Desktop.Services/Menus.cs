namespace NetWiv.Desktop.Services;

[Flags]
public enum ShortcutModifiers { None = 0, Alt = 1, Control = 2, Shift = 4, Super = 8, Primary = 16 }

public enum ShortcutKey
{
    None, A, B, C, D, E, F, G, H, I, J, K, L, M, N, O, P, Q, R, S, T, U, V, W, X, Y, Z,
    D0, D1, D2, D3, D4, D5, D6, D7, D8, D9,
    F1, F2, F3, F4, F5, F6, F7, F8, F9, F10, F11, F12, F13, F14, F15, F16, F17, F18, F19, F20, F21, F22, F23, F24,
    Enter, Escape, Tab, Space, Backspace, Delete, Insert, Home, End, PageUp, PageDown, Left, Right, Up, Down,
    Minus, Equal, LeftBracket, RightBracket, Backslash, Semicolon, Quote, Comma, Period, Slash, Backquote
}

public enum MenuAction { None, Undo, Redo, Cut, Copy, Paste, SelectAll, About, Hide, HideOthers, ShowAll, Quit, Minimize, Maximize, Restore, CloseWindow, Fullscreen, Services, BringAllToFront }
public enum MenuPlacement { Window, Application }

/// <summary>A logical key and explicit modifiers; Primary is Control on Windows/Linux and Command on macOS.</summary>
public readonly record struct Shortcut
{
    public Shortcut(ShortcutKey key, ShortcutModifiers modifiers)
    {
        if (key is <= ShortcutKey.None or > ShortcutKey.Backquote) throw new ArgumentOutOfRangeException(nameof(key));
        if ((modifiers & ~(ShortcutModifiers.Alt | ShortcutModifiers.Control | ShortcutModifiers.Shift | ShortcutModifiers.Super | ShortcutModifiers.Primary)) != 0)
            throw new ArgumentOutOfRangeException(nameof(modifiers));
        Key = key;
        Modifiers = modifiers;
    }

    public ShortcutKey Key { get; }
    public ShortcutModifiers Modifiers { get; }
}

public sealed record MenuItemOptions
{
    /// <summary>Literal title. An ampersand is escaped by the Windows adapter.</summary>
    public required string Text { get; init; }
    public bool Enabled { get; init; } = true;
    public bool Checked { get; init; }
    /// <summary>Toggle Checked transactionally before raising Activated.</summary>
    public bool CheckOnActivate { get; init; }
    /// <summary>GTK icon-theme name for the small menu icon.</summary>
    public string? ThemeIcon { get; init; }
    public Shortcut? Shortcut { get; init; }
    public PixelBuffer? Icon { get; init; }
    public MenuAction Action { get; init; }
    public AboutMetadata? About { get; init; }
}

/// <summary>
/// A UI-owned logical menu graph. A node may occur in several parents. Every native
/// representation is prepared before a mutation is committed to the logical graph.
/// </summary>
public sealed class DesktopMenus : IDisposable
{
    private readonly IUiDispatcher dispatcher;
    private readonly IMenuDriver driver;
    private readonly HashSet<MenuRoot> roots = [];
    private readonly Dictionary<long, MenuNode> nodes = [];
    private readonly Dictionary<MenuContainer, int> nativeReferences = [];
    private readonly Dictionary<MenuContainer, int> popupReferences = [];
    private readonly HashSet<SnapshotImages> retainedImages = [];
    private readonly List<MenuAttachment> attachments = [];
    private long nextId;
    private bool disposed;

    internal DesktopMenus(IUiDispatcher dispatcher, IMenuDriver driver)
    {
        this.dispatcher = dispatcher;
        this.driver = driver;
        driver.Activate = Activate;
        driver.WindowDestroyed = WindowDestroyed;
    }

    public event Action<MenuNode>? Activated;
    internal int ActivationSubscriberCount => Activated?.GetInvocationList().Length ?? 0;
    public IReadOnlySet<MenuAction> SupportedActions => driver is IMenuActionDriver actions ? actions.SupportedActions : EmptyActions;
    /// <summary>A native menu action failed after its asynchronous admission. Called on the UI dispatcher.</summary>
    public event Action<Exception>? ActionFailed;
    internal void ReportActionFailure(Exception error)
    {
        using var scope = UiExecutionContext.Suppress();
        try { dispatcher.Post(() => { if (!disposed) ActionFailed?.Invoke(error); }); }
        catch (InvalidOperationException) when (disposed || dispatcher is QueuedUiDispatcher { IsAdmissionOpen: false }) { }
    }
    private static readonly IReadOnlySet<MenuAction> EmptyActions = new HashSet<MenuAction> { MenuAction.None };
    public bool SupportsPopup => driver is IMenuPopupDriver;
    public bool SupportsApplicationMenu => driver is IApplicationMenuDriver { SupportsApplicationMenu: true };
    // Platform tray projections prepare all fallible work before window mutation.
    // Commit callbacks may only swap prepared native representations and release old ones.
    internal event Action<Func<MenuRoot, MenuSnapshot>>? PreparingChange;
    internal event Action? ChangeCommitted;
    internal event Action? ChangeAborted;

    public MenuRoot CreateMenu()
    {
        VerifyAccess();
        var menu = new MenuRoot(this);
        roots.Add(menu);
        return menu;
    }

    public MenuNode CreateItem(MenuItemOptions options)
    {
        VerifyAccess();
        Validate(options);
        var node = new MenuNode(this, ++nextId, options, false, false);
        nodes.Add(node.Id, node);
        return node;
    }

    public MenuNode CreateSubmenu(string text)
    {
        VerifyAccess();
        var node = new MenuNode(this, ++nextId, new MenuItemOptions { Text = text }, true, false);
        Validate(node.Options);
        nodes.Add(node.Id, node);
        return node;
    }

    public MenuNode CreateSeparator()
    {
        VerifyAccess();
        var node = new MenuNode(this, ++nextId, new MenuItemOptions { Text = "" }, false, true);
        nodes.Add(node.Id, node);
        return node;
    }

    /// <summary>Release exactly the supplied owned objects after detaching all incoming graph and native references.
    /// This operation is atomic; it never recursively releases shared or caller-held descendants.</summary>
    public void ReleaseDetached(params MenuContainer[] objects)
    {
        if (!TryReleaseDetached(objects)) throw new InvalidOperationException("A menu object is retained by an active native popup or About panel.");
    }

    /// <summary>Returns false only while a native popup or About panel retains an otherwise detached object set.
    /// Ownership, incoming graph references and live window/tray attachments still throw.</summary>
    public bool TryReleaseDetached(params MenuContainer[] objects)
    {
        VerifyAccess();
        ArgumentNullException.ThrowIfNull(objects);
        var selected = objects.ToHashSet();
        foreach (var item in selected) Owns(item);
        if (attachments.Any(attachment => selected.Contains(attachment.Menu)) ||
            selected.Any(item => nativeReferences.ContainsKey(item)))
            throw new InvalidOperationException("A menu object is still attached to a native window, tray or popup.");
        if (roots.Cast<MenuContainer>().Concat(nodes.Values).Any(parent => !selected.Contains(parent) && parent.Children.Any(selected.Contains)))
            throw new InvalidOperationException("A menu object is still referenced by another owned graph object.");
        if (selected.Any(item => popupReferences.ContainsKey(item))) return false;
        if (driver is IMenuReclamationDriver reclamation)
            reclamation.Release(selected.OfType<MenuNode>().Select(node => node.Id).ToHashSet());
        foreach (var item in selected)
        {
            if (item is MenuRoot root) roots.Remove(root);
            else nodes.Remove(((MenuNode)item).Id);
            item.Children = [];
            item.Released = true;
        }
        return true;
    }

    /// <summary>Exact image objects still held by this root's native popups or About panels, including retired snapshots.</summary>
    public IReadOnlyList<PixelBuffer> GetRetainedImages(MenuRoot menu)
    {
        VerifyAccess(); Owns(menu);
        return retainedImages.Where(value => ReferenceEquals(value.Root, menu)).SelectMany(value => value.Images).Distinct().ToArray();
    }

    // A tray holds its logical root. A popup additionally holds the exact snapshot's
    // nodes, since its native projection may outlive a subsequent logical mutation.
    internal IDisposable Retain(MenuRoot root, MenuSnapshot? snapshot = null)
    {
        VerifyAccess(); Owns(root);
        var retained = new HashSet<MenuContainer> { root };
        var images = new HashSet<PixelBuffer>();
        void Add(MenuEntry entry)
        {
            retained.Add(nodes[entry.Id]);
            if (entry.Options.Icon is { } rowIcon) images.Add(rowIcon);
            if (entry.Options.About?.Icon is { } aboutIcon) images.Add(aboutIcon);
            foreach (var child in entry.Children) Add(child);
        }
        if (snapshot is not null) foreach (var entry in snapshot.Items) Add(entry);
        var references = snapshot is null ? nativeReferences : popupReferences;
        foreach (var item in retained) references[item] = references.GetValueOrDefault(item) + 1;
        var snapshotImages = new SnapshotImages(root, images);
        retainedImages.Add(snapshotImages);
        return new NativeReference(references, retained, retainedImages, snapshotImages);
    }

    internal IDisposable RetainAbout(MenuSnapshot snapshot, long id)
    {
        VerifyAccess();
        var root = snapshot.Root ?? throw new InvalidOperationException("About requires an owned menu snapshot.");
        Owns(root);
        MenuEntry? Find(IEnumerable<MenuEntry> entries)
        {
            foreach (var entry in entries) { if (entry.Id == id) return entry; if (Find(entry.Children) is { } child) return child; }
            return null;
        }
        var selected = Find(snapshot.Items) ?? throw new InvalidOperationException("The About command is absent from the snapshot.");
        var retained = new HashSet<MenuContainer> { root, nodes[id] };
        foreach (var item in retained) popupReferences[item] = popupReferences.GetValueOrDefault(item) + 1;
        var images = new SnapshotImages(root, selected.Options.About?.Icon is { } icon ? [icon] : []);
        retainedImages.Add(images);
        return new NativeReference(popupReferences, retained, retainedImages, images);
    }

    private sealed record SnapshotImages(MenuRoot Root, HashSet<PixelBuffer> Images);

    private sealed class NativeReference(Dictionary<MenuContainer, int> references, HashSet<MenuContainer> retained,
        HashSet<SnapshotImages> images, SnapshotImages snapshotImages) : IDisposable
    {
        private bool released;
        public void Dispose()
        {
            if (released) return;
            released = true;
            images.Remove(snapshotImages);
            foreach (var item in retained)
                if (references.TryGetValue(item, out var count))
                {
                    if (count == 1) references.Remove(item);
                    else references[item] = count - 1;
                }
        }
    }

    /// <summary>The caller must detach before closing the owning window. Native destruction also detaches.</summary>
    public MenuAttachment Attach(MenuRoot menu, INativeWindowHandle window)
    {
        VerifyAccess();
        Owns(menu);
        ArgumentNullException.ThrowIfNull(window);
        if (window.Handle == 0) throw new ObjectDisposedException(nameof(window));
        if (attachments.Any(a => a.Window == window.Handle)) throw new InvalidOperationException("A menu is already attached to this window.");
        var attachment = new MenuAttachment(this, menu, window.Handle, window.Platform) { MenuTarget = window as IWindowMenuTarget };
        var desired = attachments.Append(attachment).ToArray();
        driver.Replace(desired.Select(a => BuildAttachment(a, null, null)).ToArray());
        attachments.Add(attachment);
        return attachment;
    }

    public MenuAttachment AttachApplication(MenuRoot menu)
    {
        VerifyAccess(); Owns(menu);
        if (!SupportsApplicationMenu) throw new NotSupportedException("This platform does not provide an application menu.");
        if (attachments.Any(a => a.Placement == MenuPlacement.Application)) throw new InvalidOperationException("An application menu is already attached.");
        var attachment = new MenuAttachment(this, menu, 0, "application", MenuPlacement.Application);
        driver.Replace(attachments.Append(attachment).Select(a => BuildAttachment(a, null, null)).ToArray());
        attachments.Add(attachment);
        return attachment;
    }

    public void Popup(MenuRoot menu, INativeWindowHandle parent, PhysicalPoint? position = null)
    {
        VerifyAccess(); Owns(menu); ArgumentNullException.ThrowIfNull(parent);
        if (parent.Handle == 0) throw new ObjectDisposedException(nameof(parent));
        if (driver is not IMenuPopupDriver popup) throw new NotSupportedException("This platform does not support popup menus.");
        var snapshot = Build(menu);
        var reference = Retain(menu, snapshot);
        try { popup.ShowPopup(snapshot, parent, position, reference.Dispose); }
        catch { reference.Dispose(); throw; }
    }

    internal void Update(MenuNode node, MenuItemOptions options)
    {
        VerifyAccess();
        Owns(node);
        Validate(options);
        if (node.IsSeparator) throw new InvalidOperationException("A separator has no mutable state.");
        if (node.IsSubmenu && (options.Shortcut is not null || options.Checked || options.CheckOnActivate || options.Action != MenuAction.None))
            throw new ArgumentException("Submenus cannot be checked or have a shortcut.", nameof(options));
        Apply(null, new KeyValuePair<MenuNode, MenuItemOptions>(node, options), () => node.Options = options);
    }

    internal void SetItems(MenuContainer parent, IReadOnlyList<MenuNode> items)
    {
        VerifyAccess();
        Owns(parent);
        ArgumentNullException.ThrowIfNull(items);
        var copy = items.ToArray();
        foreach (var node in copy) Owns(node);
        var change = new KeyValuePair<MenuContainer, MenuNode[]>(parent, copy);
        // Validate even detached graphs, including cycles not reachable from a root.
        if (parent is MenuNode subtree)
            BuildNode(subtree, change, null, []);
        Apply(change, null, () => parent.Children = copy);
    }

    private void Apply(KeyValuePair<MenuContainer, MenuNode[]>? children, KeyValuePair<MenuNode, MenuItemOptions>? state, Action commit)
    {
        foreach (var root in roots) Build(root, children, state);
        try
        {
            PreparingChange?.Invoke(root => { Owns(root); return Build(root, children, state); });
            driver.Replace(attachments.Select(a => BuildAttachment(a, children, state)).ToArray());
        }
        catch { ChangeAborted?.Invoke(); throw; }
        commit();
        ChangeCommitted?.Invoke();
    }

    internal MenuSnapshot Build(MenuRoot menu) { VerifyAccess(); Owns(menu); return Build(menu, null, null); }

    private MenuSnapshot Build(MenuRoot root, KeyValuePair<MenuContainer, MenuNode[]>? children,
        KeyValuePair<MenuNode, MenuItemOptions>? state)
    {
        var items = Items(root, children).Select(n => BuildNode(n, children, state, [])).ToArray();
        var shortcuts = new Dictionary<Shortcut, long>();
        void Index(MenuEntry item, bool parentEnabled)
        {
            var enabled = parentEnabled && item.Options.Enabled;
            if (enabled && item.Options.Shortcut is { } shortcut)
            {
                if (shortcuts.TryGetValue(shortcut, out var id) && id != item.Id)
                    throw new InvalidOperationException("Two different items use the same shortcut in this menu.");
                shortcuts[shortcut] = item.Id;
            }
            foreach (var child in item.Children) Index(child, enabled);
        }
        foreach (var item in items) Index(item, true);
        return new MenuSnapshot(items, shortcuts, root);
    }

    private static MenuNode[] Items(MenuContainer parent, KeyValuePair<MenuContainer, MenuNode[]>? change) =>
        change is { } c && ReferenceEquals(c.Key, parent) ? c.Value : parent.Children;

    private static MenuEntry BuildNode(MenuNode node, KeyValuePair<MenuContainer, MenuNode[]>? children,
        KeyValuePair<MenuNode, MenuItemOptions>? state, HashSet<MenuNode> path)
    {
        if (!path.Add(node)) throw new InvalidOperationException("A submenu cannot contain itself.");
        var options = state is { } s && ReferenceEquals(s.Key, node) ? s.Value : node.Options;
        var entries = Items(node, children).Select(n => BuildNode(n, children, state, path)).ToArray();
        path.Remove(node);
        return new MenuEntry(node.Id, options, node.IsSubmenu, node.IsSeparator, entries);
    }

    private MenuAttachmentSnapshot BuildAttachment(MenuAttachment a, KeyValuePair<MenuContainer, MenuNode[]>? children,
        KeyValuePair<MenuNode, MenuItemOptions>? state) => new(a.Window, a.Platform, Build(a.Menu, children, state), a.Placement, a.MenuTarget);

    private void Activate(long id) => Activate(id, null);

    // Native projectors may retain an older popup snapshot. Recheck the exact
    // occurrence without holding a lock or running application code inline.
    internal void ActivateOccurrence(long id, Func<bool> admission) => Activate(id, admission);

    private void Activate(long id, Func<bool>? admission)
    {
        if (disposed || admission?.Invoke() == false) return;
        if (!nodes.TryGetValue(id, out var item) || !item.Options.Enabled || item.IsSeparator || item.IsSubmenu) return;
        // The event identity is captured before queueing. Mutation and disposal in a callback are safe.
        using var execution = UiExecutionContext.Suppress();
        dispatcher.Post(() =>
        {
            if (disposed || !nodes.TryGetValue(id, out var current) || !ReferenceEquals(current, item)
                || !item.Options.Enabled || admission?.Invoke() == false) return;
            if (item.Options.CheckOnActivate)
            {
                try { Update(item, item.Options with { Checked = !item.Options.Checked }); }
                catch (Exception error) { ReportActionFailure(error); return; }
            }
            Activated?.Invoke(item);
        });
    }

    private void WindowDestroyed(nint window)
    {
        var attachment = attachments.FirstOrDefault(a => a.Window == window);
        if (attachment is null) return;
        attachments.Remove(attachment);
        attachment.Detached = true;
    }

    internal void Detach(MenuAttachment attachment)
    {
        VerifyAccess();
        if (attachment.Detached) return;
        driver.Replace(attachments.Where(a => a != attachment).Select(a => BuildAttachment(a, null, null)).ToArray());
        attachments.Remove(attachment);
        attachment.Detached = true;
    }

    internal void VerifyAccess()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!dispatcher.CheckAccess()) throw new InvalidOperationException("Menu operations must run on the owning UI dispatcher.");
    }

    private void Owns(MenuContainer value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (!ReferenceEquals(value.Owner, this)) throw new ArgumentException("The menu belongs to another service.");
        ObjectDisposedException.ThrowIf(value.Released, value);
    }

    internal void VerifyAccess(MenuContainer value) { VerifyAccess(); Owns(value); }
    internal int RetainedNodeCount => nodes.Count;
    internal int NativeReferenceCount => nativeReferences.Count + popupReferences.Count;

    private void Validate(MenuItemOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Text);
        if (options.Text.Contains('\0') || options.Text.Contains('\t'))
            throw new ArgumentException("Menu text cannot contain NUL or tab characters.", nameof(options));
        if (options.ThemeIcon is { } name)
        {
            if (driver is not LinuxMenuDriver) throw new NotSupportedException("Theme icons require GTK.");
            if (options.Icon is not null || string.IsNullOrWhiteSpace(name) || name.IndexOfAny(['/', '\\', '\0']) >= 0)
                throw new ArgumentException("Choose one GTK icon name or a pixel icon.", nameof(options));
        }
        if (options.Shortcut is { Key: ShortcutKey.None }) throw new ArgumentException("A shortcut must contain a key.", nameof(options));
        if (!Enum.IsDefined(options.Action)) throw new ArgumentOutOfRangeException(nameof(options));
        if (options.About is not null && options.Action != MenuAction.About)
            throw new ArgumentException("About metadata requires the About menu action.", nameof(options));
        options.About?.Validate();
        if (options.Action != MenuAction.None && !SupportedActions.Contains(options.Action))
            throw new NotSupportedException("This platform does not support the requested native menu action.");
    }

    public void Dispose()
    {
        if (disposed) return;
        VerifyAccess();
        driver.Replace([]);
        foreach (var attachment in attachments) attachment.Detached = true;
        attachments.Clear();
        driver.Dispose();
        roots.Clear();
        nodes.Clear();
        nativeReferences.Clear();
        popupReferences.Clear();
        retainedImages.Clear();
        disposed = true;
    }
}

public abstract class MenuContainer
{
    internal MenuContainer(DesktopMenus owner) => Owner = owner;
    internal DesktopMenus Owner { get; }
    internal bool Released { get; set; }
    internal MenuNode[] Children { get; set; } = [];
    public IReadOnlyList<MenuNode> Items { get { Owner.VerifyAccess(this); return Array.AsReadOnly(Children); } }
    /// <summary>Replace the complete child list as one native transaction. Repeated nodes are supported.</summary>
    public void SetItems(params MenuNode[] items)
    {
        if (this is MenuNode { IsSubmenu: false }) throw new InvalidOperationException("Only submenus can contain items.");
        Owner.SetItems(this, items);
    }
}

public sealed class MenuRoot : MenuContainer
{
    internal MenuRoot(DesktopMenus owner) : base(owner) { }
}

public sealed class MenuNode : MenuContainer
{
    internal MenuNode(DesktopMenus owner, long id, MenuItemOptions options, bool submenu, bool separator) : base(owner)
        => (Id, Options, IsSubmenu, IsSeparator) = (id, options, submenu, separator);
    public long Id { get; }
    public bool IsSubmenu { get; }
    public bool IsSeparator { get; }
    internal MenuItemOptions Options { get; set; }
    public MenuItemOptions State { get { Owner.VerifyAccess(this); return Options; } }
    public void Update(MenuItemOptions options) => Owner.Update(this, options);
}

public sealed class MenuAttachment : IDisposable
{
    private readonly DesktopMenus owner;
    internal MenuAttachment(DesktopMenus owner, MenuRoot menu, nint window, string platform, MenuPlacement placement = MenuPlacement.Window)
        => (this.owner, Menu, Window, Platform, Placement) = (owner, menu, window, platform, placement);
    internal MenuRoot Menu { get; }
    internal nint Window { get; }
    internal string Platform { get; }
    internal MenuPlacement Placement { get; }
    internal IWindowMenuTarget? MenuTarget { get; init; }
    internal bool Detached { get; set; }
    public void Dispose() { if (!Detached) owner.Detach(this); }
}

internal sealed record MenuEntry(long Id, MenuItemOptions Options, bool Submenu, bool Separator, MenuEntry[] Children);
internal sealed record CommandPath(CommandPath? Parent, long Node)
{
    internal bool Matches(MenuRoot root, MenuAction action)
    {
        if (root.Released) return false;
        MenuContainer? Resolve(CommandPath path)
        {
            var parent = path.Parent is null ? root : Resolve(path.Parent);
            return parent?.Children.FirstOrDefault(node => node.Id == path.Node && !node.Released && node.Options.Enabled);
        }
        return Resolve(this) is MenuNode { IsSubmenu: false, IsSeparator: false } node && node.Options.Action == action;
    }
}
internal sealed record MenuSnapshot(MenuEntry[] Items, IReadOnlyDictionary<Shortcut, long> Shortcuts, MenuRoot? Root = null);
internal sealed record MenuAttachmentSnapshot(nint Window, string Platform, MenuSnapshot Menu, MenuPlacement Placement = MenuPlacement.Window, IWindowMenuTarget? MenuTarget = null);

internal interface IMenuActionDriver { IReadOnlySet<MenuAction> SupportedActions { get; } }
internal interface IMenuPopupDriver { void ShowPopup(MenuSnapshot menu, INativeWindowHandle parent, PhysicalPoint? position, Action closed); }
internal interface IApplicationMenuDriver { bool SupportsApplicationMenu => true; }
internal interface IMenuReclamationDriver { void Release(IReadOnlySet<long> nodes); }

internal interface IMenuDriver : IDisposable
{
    Action<long>? Activate { get; set; }
    Action<nint>? WindowDestroyed { get; set; }
    // Either every replacement succeeds or existing attachments are restored.
    void Replace(IReadOnlyList<MenuAttachmentSnapshot> attachments);
}
