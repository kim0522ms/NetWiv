using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;
using NetWiv.Desktop.Services;

namespace NetWiv.Desktop.Bindings;

/// <summary>Static guest bindings. Add this instance to the builder's lifecycle and explicitly grant endpoints.</summary>
public sealed partial class DesktopGuestBindings : IDesktopLifecycle
{
    private const string Prefix = "desktop.";
    private readonly DesktopBindingOptions options;
    private readonly Dictionary<string, HashSet<string>> access;
    private readonly HashSet<string> applicationEventSources;
    private readonly HashSet<string> applicationMenuSources;
    private readonly string pathBaseDirectory;
    private readonly Dictionary<DesktopWindow, GuestMenu> attachedWindowMenus = new(ReferenceEqualityComparer.Instance);
    private GuestMenu? attachedApplicationMenu;
    private readonly Dictionary<(string View, string Epoch), DocumentResources> documents = [];
    private readonly List<EventSubscription> subscriptions = [];
    private DesktopSession? session;
    private readonly DesktopBindingJson json = DesktopBindingJson.Default;

    public DesktopGuestBindings(DesktopBindingOptions? options = null)
    {
        this.options = (options ?? new()) with
        { RestartPlan = options?.RestartPlan is { } restart ? restart with { Arguments = restart.Arguments.ToArray() } : null };
        access = this.options.WindowAccess.ToDictionary(pair => pair.Key,
            pair => new HashSet<string>(pair.Value, StringComparer.Ordinal), StringComparer.Ordinal);
        applicationEventSources = new(this.options.ApplicationEventSources, StringComparer.Ordinal);
        applicationMenuSources = new(this.options.ApplicationMenuSources, StringComparer.Ordinal);
        if (!Path.IsPathFullyQualified(this.options.PathBaseDirectory)) throw new ArgumentException("PathBaseDirectory must be absolute.", nameof(options));
        pathBaseDirectory = Path.GetFullPath(this.options.PathBaseDirectory);
    }

    public void Register(EndpointRegistry endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        endpoints = endpoints.ForDocumentsOnly();
        Add(endpoints, "webview.getFilePath", json.EmptyRequest, json.String, (_, context) => context.BrowserFilePath!);
        Add(endpoints, "app.info", json.EmptyRequest, json.DesktopAppInfo,
            (_, context) => new(options.ApplicationName, options.ApplicationVersion, context.WindowId));
        Add(endpoints, "app.windows", json.EmptyRequest, json.StringArray, (_, context) =>
            Session.Windows.Where(window => Allowed(context, window.Id)).Select(window => window.Id).ToArray());
        AddAsync(endpoints, "app.capabilities", json.EmptyRequest, json.DesktopEnvironmentInfo,
            async (_, _) => new((int)await Session.GetCapabilitiesAsync().ConfigureAwait(false), options.RestartPlan is not null && Session.CanRestart));
        AddAsync(endpoints, "app.monitors", json.EmptyRequest, json.DesktopMonitorArray,
            async (_, _) => (await Session.GetMonitorsAsync().ConfigureAwait(false)).ToArray());
        AddAsync(endpoints, "app.currentMonitor", json.WindowTarget, json.DesktopMonitor,
            async (r, c) => (await Session.GetCurrentMonitorAsync(Target(c, r.WindowId)).ConfigureAwait(false))!);
        AddAsync(endpoints, "app.monitorFromPoint", json.MonitorPointRequest, json.DesktopMonitor,
            async (r, _) => (await Session.GetMonitorFromPointAsync(r.Point).ConfigureAwait(false))!);
        Mutate(endpoints, "app.show", json.EmptyRequest, (_, _) => Session.ShowAsync());
        Mutate(endpoints, "app.hide", json.EmptyRequest, (_, _) => Session.HideAsync());
        Mutate(endpoints, "app.restart", json.EmptyRequest, (_, _) =>
            Session.RequestRestartAsync(options.RestartPlan ?? throw new NotSupportedException("A trusted restart target was not configured.")));
        endpoints.Add(Prefix + "app.exit", json.EmptyRequest, json.Boolean, async (_, context, token) =>
        {
            await OnUi(context, token, () => true).ConfigureAwait(false);
            await Session.StopAsync().ConfigureAwait(false);
            return true;
        });
        AddAsync(endpoints, "window.info", json.WindowTarget, json.DesktopWindowInfo, async (request, context) =>
        {
            var host = Features(context, request.WindowId);
            return new((int)host.Capabilities, await host.GetSnapshotAsync().ConfigureAwait(false));
        });
        Mutate(endpoints, "window.title", json.WindowTitleRequest, (r, c) => Target(c, r.WindowId).Host.SetTitleAsync(ValidateText(r.Title, 4096)));
        Mutate(endpoints, "window.size", json.WindowSizeRequest, (r, c) =>
        {
            if (r.Width is <= 0 or > 32768 || r.Height is <= 0 or > 32768) throw new ArgumentOutOfRangeException(nameof(r));
            return Target(c, r.WindowId).Host.SetBoundsAsync(r.Width, r.Height);
        });
        Mutate(endpoints, "window.position", json.WindowPositionRequest, (r, c) => Features(c, r.WindowId).SetPositionAsync(r.Position));
        Mutate(endpoints, "window.clientSize", json.WindowClientSizeRequest, (r, c) =>
        {
            if (!double.IsFinite(r.Size.Width) || !double.IsFinite(r.Size.Height)
                || r.Size.Width is <= 0 or > 32768 || r.Size.Height is <= 0 or > 32768)
                throw new ArgumentOutOfRangeException(nameof(r));
            return Features(c, r.WindowId).SetClientSizeAsync(r.Size);
        });
        Mutate(endpoints, "window.state", json.WindowStateRequest, (r, c) => Features(c, r.WindowId).SetStateAsync(Defined(r.State)));
        Mutate(endpoints, "window.visible", json.WindowFlagRequest, (r, c) => Features(c, r.WindowId).SetVisibleAsync(r.Value));
        Mutate(endpoints, "window.decorated", json.WindowFlagRequest, (r, c) => Features(c, r.WindowId).SetDecorationsAsync(r.Value));
        Mutate(endpoints, "window.resizable", json.WindowFlagRequest, (r, c) => Features(c, r.WindowId).SetResizableAsync(r.Value));
        Mutate(endpoints, "window.topmost", json.WindowFlagRequest, (r, c) => Features(c, r.WindowId).SetAlwaysOnTopAsync(r.Value));
        Mutate(endpoints, "window.enabled", json.WindowFlagRequest, (r, c) => Features(c, r.WindowId).SetEnabledAsync(r.Value));
        Mutate(endpoints, "window.focusable", json.WindowFlagRequest, async (r, c) =>
        {
            var target = Target(c, r.WindowId);
            using var ownership = UiExecutionContext.Constrain(() => !target.IsClosed
                && Session.TryGetWindow(target.Id, out var current) && ReferenceEquals(current, target), target.Lifetime);
            await target.SetFocusableAsync(r.Value, target.Lifetime).ConfigureAwait(false);
        });
        Mutate(endpoints, "window.constraints", json.WindowConstraintsRequest, (r, c) => Features(c, r.WindowId).SetSizeConstraintsAsync(r.Constraints));
        Mutate(endpoints, "window.effect", json.WindowEffectRequest, (r, c) => Features(c, r.WindowId).SetEffectsAsync(Defined(r.Effect)));
        Mutate(endpoints, "window.center", json.WindowTarget, (r, c) => Features(c, r.WindowId).CenterAsync());
        Mutate(endpoints, "window.focus", json.WindowTarget, (r, c) => Target(c, r.WindowId).Host.FocusAsync());
        endpoints.Add(Prefix + "window.close", json.WindowTarget, json.Boolean, async (r, c, token) =>
            await Session.InvokeForDocumentAsync(c, _ => Target(c, r.WindowId).RequestCloseAsync(), token).ConfigureAwait(false));
        AddAsync(endpoints, "webview.info", json.WebViewTarget, json.WebViewInfo, (r, c) => WithView<WebViewInfo>(c, r.WindowId, r.WebViewId, async selected =>
        {
            var view = selected.Host as IWebViewFeaturesHost ?? throw new NotSupportedException("WebView features are unavailable.");
            return new((int)view.Capabilities, await view.GetSnapshotAsync().ConfigureAwait(false));
        }));
        Mutate(endpoints, "webview.navigate", json.WebViewNavigationRequest, (r, c) =>
            WithView(c, r.WindowId, r.WebViewId, view => view.NavigateAsync(NavigationUrl(r.Url))));
        Mutate(endpoints, "webview.reload", json.WebViewTarget, (r, c) => WithView(c, r.WindowId, r.WebViewId, view => view.ReloadAsync()));
        Mutate(endpoints, "webview.stop", json.WebViewTarget, (r, c) => WithView(c, r.WindowId, r.WebViewId, view => view.StopAsync()));
        Mutate(endpoints, "webview.back", json.WebViewTarget, (r, c) => WithView(c, r.WindowId, r.WebViewId, view => view.GoBackAsync()));
        Mutate(endpoints, "webview.forward", json.WebViewTarget, (r, c) => WithView(c, r.WindowId, r.WebViewId, view => view.GoForwardAsync()));
        Mutate(endpoints, "webview.zoom", json.WebViewZoomRequest, (r, c) =>
        {
            if (!double.IsFinite(r.Factor) || r.Factor is < 0.1 or > 10) throw new ArgumentOutOfRangeException(nameof(r));
            return WithView(c, r.WindowId, r.WebViewId, view => view.SetZoomAsync(r.Factor));
        });
        Mutate(endpoints, "webview.devtools", json.WebViewFlagRequest, (r, c) => WithView(c, r.WindowId, r.WebViewId, view => view.SetDevToolsAsync(r.Value)));
        AddAsync(endpoints, "webview.browsingData", json.WebViewTarget, json.Int32,
            (r, c) => WithView<int>(c, r.WindowId, r.WebViewId, async view => (int)await view.GetSupportedBrowsingDataAsync().ConfigureAwait(false)));
        Mutate(endpoints, "webview.clearBrowsingData", json.BrowsingDataRequest, (r, c) =>
        {
            if (r.Kinds == BrowsingDataKinds.None || (r.Kinds & ~BrowsingDataKinds.All) != 0)
                throw new ArgumentOutOfRangeException(nameof(r));
            return WithView(c, r.WindowId, r.WebViewId, view => view.ClearBrowsingDataAsync(r.Kinds));
        });
        Add(endpoints, "image.create", json.ImageCreateRequest, json.ImageInfo, (r, c) =>
        {
            ArgumentNullException.ThrowIfNull(r.Rgba);
            if (r.Rgba.Length > 512 * 1024) throw new ArgumentException("Guest image data exceeds 512 KiB.");
            var image = new PixelBuffer(r.Width, r.Height, r.Rgba);
            var token = Resources(c).Add(image, r.Rgba.Length);
            return new(token, image.Width, image.Height);
        });
        Add(endpoints, "image.info", json.ResourceRequest, json.ImageInfo, (r, c) =>
        {
            var image = Resources(c).Get<PixelBuffer>(r.Token);
            return new(r.Token, image.Width, image.Height);
        });
        Add(endpoints, "image.decode", json.ImageDecodeRequest, json.ImageInfo, (r, c) =>
        {
            ArgumentNullException.ThrowIfNull(r.Encoded);
            if (r.Encoded.Length > 512 * 1024) throw new ArgumentException("Encoded image data exceeds 512 KiB.");
            var service = CreateServices();
            try
            {
                var image = service.DecodeImage(r.Encoded);
                var token = Resources(c).Add(image, image.Pixels.Length);
                return new(token, image.Width, image.Height);
            }
            finally { _ = ReleaseService(service); }
        });
        Add(endpoints, "services.capabilities", json.EmptyRequest, json.DesktopServiceCapabilities, (_, _) =>
        {
            var service = CreateServices();
            try { return service.SupportedCapabilities; }
            finally { _ = ReleaseService(service); }
        });
        endpoints.AddBinary(Prefix + "image.pixels", json.ResourceRequest, async (r, c, token) =>
            await OnUi<Stream>(c, token, () => new MemoryStream(Resources(c).Get<PixelBuffer>(r.Token).Pixels.ToArray(), false)).ConfigureAwait(false));
        endpoints.Add(Prefix + "resource.close", json.ResourceRequest, json.Boolean, async (r, c, token) =>
        {
            var cleanup = await OnUi(c, token, () => Resources(c).Remove(r.Token)).ConfigureAwait(false);
            await cleanup.ConfigureAwait(false); return true;
        });
        Add(endpoints, "path.directory", json.PathRequest, json.PathResult, (r, _) =>
        {
            var paths = options.Directories ?? throw new NotSupportedException("Application directories were not configured.");
            return new(r.Directory switch
            {
                "config" => paths.Config, "data" => paths.Data, "cache" => paths.Cache,
                "runtime" => paths.Runtime, "resources" => paths.Resources,
                _ => throw new ArgumentException("Unknown application directory.")
            });
        });
        Add(endpoints, "path.knownDirectory", json.KnownDirectoryRequest, json.PathResult, (r, c) =>
        {
            var directory = Defined(r.Directory);
            var service = CreateServices();
            try
            {
                if (!service.SupportedCapabilities.Paths) throw new NotSupportedException("Known-directory queries are unavailable.");
                return new(service.GetDirectory(directory, options.ApplicationId));
            }
            finally { _ = ReleaseService(service); }
        });
        Add(endpoints, "events.emit", json.EventEmitRequest, json.EventDispatchResult, Emit);
        endpoints.AddStream(Prefix + "events.listen", json.EventListenRequest, json.EventStreamFrame, Listen);
        endpoints.AddStream(Prefix + "window.events", json.WindowTarget, json.WindowEvent, WindowEvents);
        RegisterMenus(endpoints);
        RegisterTray(endpoints);
        RegisterAdvanced(endpoints);
        RegisterViews(endpoints);
        RegisterServices(endpoints);
        RegisterDialogs(endpoints);
        RegisterPaths(endpoints);
        RegisterMenuStructure(endpoints);
    }

    public ValueTask StartAsync(DesktopSession desktopSession, CancellationToken cancellationToken)
    {
        if (session is not null) throw new InvalidOperationException("Bindings have already started.");
        cancellationToken.ThrowIfCancellationRequested();
        session = desktopSession;
        session.DocumentInvalidated += Revoke;
        return ValueTask.CompletedTask;
    }

    public async ValueTask StopAsync(DesktopSession desktopSession, CancellationToken cancellationToken)
    {
        await desktopSession.Dispatcher.InvokeSystemAsync(() =>
        {
            desktopSession.DocumentInvalidated -= Revoke;
            var remaining = documents.Values.ToArray();
            documents.Clear();
            foreach (var subscription in subscriptions.ToArray()) subscription.Complete();
            subscriptions.Clear();
            foreach (var document in remaining)
            {
                try { document.Dispose(); }
                catch (Exception error) { RecordCleanupFailure(error); }
            }
            return true;
        }).ConfigureAwait(false);
        await DrainServiceCleanup().ConfigureAwait(false);
    }

    private DesktopSession Session => session ?? throw new InvalidOperationException("Bindings have not started.");
    private bool Allowed(EndpointContext context, string target) => context.WindowId == target
        || access.TryGetValue(context.WindowId, out var targets) && targets.Contains(target);
    private DesktopWindow Target(EndpointContext context, string? window)
    {
        var id = window ?? context.WindowId;
        if (!Allowed(context, id)) throw new UnauthorizedAccessException("The target window is outside this document's scope.");
        return Session.GetWindow(id);
    }
    private IWindowFeaturesHost Features(EndpointContext context, string? target) =>
        Target(context, target).Host as IWindowFeaturesHost ?? throw new NotSupportedException("Window features are unavailable.");

    private ValueTask<T> OnUi<T>(EndpointContext context, CancellationToken token, Func<T> action) =>
        Session.InvokeForDocumentAsync(context, _ =>
        {
            token.ThrowIfCancellationRequested();
            return ValueTask.FromResult(action());
        }, token);

    private void Add<TArgs, TResult>(EndpointRegistry registry, string id, JsonTypeInfo<TArgs> args,
        JsonTypeInfo<TResult> result, Func<TArgs, EndpointContext, TResult> action) =>
        registry.Add(Prefix + id, args, result, (r, c, token) => OnUi(c, token, () => action(r, c)));
    private void AddAsync<TArgs, TResult>(EndpointRegistry registry, string id, JsonTypeInfo<TArgs> args,
        JsonTypeInfo<TResult> result, Func<TArgs, EndpointContext, ValueTask<TResult>> action) =>
        registry.Add(Prefix + id, args, result, (r, c, token) =>
            Session.InvokeForDocumentAsync(c, _ => action(r, c), token));
    private void Mutate<TArgs>(EndpointRegistry registry, string id, JsonTypeInfo<TArgs> args,
        Func<TArgs, EndpointContext, ValueTask> action) =>
        registry.Add(Prefix + id, args, json.Boolean, async (r, c, token) =>
        {
            await Session.InvokeForDocumentAsync(c, _ => action(r, c), token).ConfigureAwait(false);
            return true;
        });

    private DocumentResources Resources(EndpointContext context)
    {
        var key = (context.WebViewId, context.DocumentEpoch);
        if (!documents.TryGetValue(key, out var value)) documents.Add(key, value = new(RecordCleanupFailure));
        return value;
    }
    private void Revoke(string webViewId, string epoch)
    {
        try { if (documents.Remove((webViewId, epoch), out var value)) value.Dispose(); }
        catch (Exception error) { RecordCleanupFailure(error); }
        finally
        {
            foreach (var item in subscriptions.Where(s => s.View == webViewId && s.Epoch == epoch).ToArray())
            { item.Complete(); subscriptions.Remove(item); }
        }
    }
    private static string ValidateText(string text, int maximum)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > maximum || text.Contains('\0')) throw new ArgumentException("The text is too long or contains NUL.");
        return text;
    }
    private static T Defined<T>(T value) where T : struct, Enum =>
        Enum.IsDefined(value) ? value : throw new ArgumentException("Unknown enum value.");

    private sealed class DocumentResources(Action<Exception> onFailure) : IDisposable
    {
        private readonly Dictionary<string, (object Value, int Bytes, IDisposable? Lifetime)> values = new(StringComparer.Ordinal);
        private int bytes;
        private int pendingBytes;
        public string Add(object value, int size = 0, IDisposable? lifetime = null)
        {
            if (size < 0 || values.Count >= 128 || size > 16 * 1024 * 1024 - bytes - Volatile.Read(ref pendingBytes))
                throw new InvalidOperationException("The document resource limit was reached.");
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            values.Add(token, (value, size, lifetime));
            bytes += size;
            return token;
        }
        public T Get<T>(string token) where T : class =>
            token is not null && values.TryGetValue(token, out var item) && item.Value is T value ? value
                : throw new UnauthorizedAccessException("The resource is unavailable to this document.");
        public int Resize(string token, int size)
        {
            if (token is null || !values.TryGetValue(token, out var item))
                throw new UnauthorizedAccessException("The resource is unavailable to this document.");
            if (size < 0 || size > 16 * 1024 * 1024 - (bytes - item.Bytes) - Volatile.Read(ref pendingBytes))
                throw new InvalidOperationException("The document resource limit was reached.");
            bytes = bytes - item.Bytes + size;
            values[token] = (item.Value, size, item.Lifetime);
            return item.Bytes;
        }
        public Task Remove(string token)
        {
            if (token is null || !values.Remove(token, out var item))
                throw new UnauthorizedAccessException("The resource is unavailable to this document.");
            Interlocked.Add(ref pendingBytes, item.Bytes);
            bytes -= item.Bytes;
            Exception? failure = null;
            try { item.Lifetime?.Dispose(); }
            catch (Exception error) { failure = error; onFailure(error); }
            var pending = item.Lifetime is IGuestResourceCleanup owned ? owned.Cleanup : Task.CompletedTask;
            return FinishRemoval(pending, failure, item.Bytes);
        }
        private async Task FinishRemoval(Task pending, Exception? failure, int charge)
        {
            try { await AwaitCleanup(pending, failure).ConfigureAwait(false); }
            finally { Interlocked.Add(ref pendingBytes, -charge); }
        }
        public void Dispose()
        {
            var snapshot = values.Values.ToArray();
            values.Clear(); bytes = 0;
            List<Exception>? failures = null;
            foreach (var item in snapshot)
            {
                try { item.Lifetime?.Dispose(); }
                catch (Exception error) { (failures ??= []).Add(error); }
            }
            if (failures is not null) throw new AggregateException("Guest resource disposal failed.", failures);
        }
    }

    private sealed class BoundedEvents<T> : IDisposable
    {
        private readonly Channel<T> channel = Channel.CreateBounded<T>(new BoundedChannelOptions(32)
        { SingleReader = true, SingleWriter = false, AllowSynchronousContinuations = false, FullMode = BoundedChannelFullMode.Wait });
        public void Publish(T item)
        {
            TryPublish(item);
        }
        public bool TryPublish(T item)
        {
            if (channel.Writer.TryWrite(item)) return true;
            channel.Writer.TryComplete(new InvalidOperationException("The guest event consumer fell behind."));
            return false;
        }
        public IAsyncEnumerable<T> Read(CancellationToken token) => channel.Reader.ReadAllAsync(token);
        public void Dispose() => channel.Writer.TryComplete();
    }

    private async IAsyncEnumerable<WindowEvent> WindowEvents(WindowTarget request, EndpointContext context,
        [EnumeratorCancellation] CancellationToken token)
    {
        using var events = new BoundedEvents<WindowEvent>();
        var window = await OnUi(context, token, () =>
        {
            var target = Target(context, request.WindowId); target.Changed += events.Publish; return target;
        }).ConfigureAwait(false);
        try { await foreach (var item in events.Read(token).ConfigureAwait(false)) yield return item; }
        finally { await Session.Dispatcher.InvokeSystemAsync(() => { window.Changed -= events.Publish; return true; }).ConfigureAwait(false); }
    }

    private void RegisterMenus(EndpointRegistry endpoints)
    {
        Add(endpoints, "menu.create", json.MenuCreateRequest, json.ResourceToken, (r, c) =>
        {
            ArgumentNullException.ThrowIfNull(r.Items);
            var service = CreateServices();
            try
            {
                var menu = BuildGuestMenu(service, r.Items, c);
                return new(Resources(c).Add(menu, menu.ImageBytes(), menu));
            }
            catch { _ = ReleaseService(service); throw; }
        });
        Add(endpoints, "menu.attach", json.MenuAttachRequest, json.Boolean, (r, c) =>
        {
            var menu = Resources(c).Get<GuestMenu>(r.Token);
            if (menu.Attachment is not null) throw new InvalidOperationException("The menu is already attached.");
            var target = Target(c, r.WindowId);
            if (attachedWindowMenus.ContainsKey(target)) throw new InvalidOperationException("This window already has a guest menu.");
            var host = target.Host as INativeWindowHandle ?? throw new NotSupportedException("Native menu attachment is unavailable.");
            menu.Attachment = menu.Service.Menus.Attach(menu.Root, host);
            attachedWindowMenus.Add(target, menu);
            menu.ReleaseAttachmentOwnership = () => attachedWindowMenus.Remove(target);
            return true;
        });
        Add(endpoints, "menu.detach", json.ResourceRequest, json.Boolean, (r, c) =>
        {
            var menu = Resources(c).Get<GuestMenu>(r.Token); menu.Attachment?.Dispose(); menu.Attachment = null;
            menu.ReleaseAttachmentOwnership?.Invoke(); menu.ReleaseAttachmentOwnership = null; return true;
        });
        Add(endpoints, "menu.attachApplication", json.ResourceRequest, json.Boolean, (r, c) =>
        {
            if (!applicationMenuSources.Contains(c.WindowId)) throw new UnauthorizedAccessException("Application menu attachment was not configured for this source.");
            var menu = Resources(c).Get<GuestMenu>(r.Token);
            if (menu.Attachment is not null) throw new InvalidOperationException("The menu is already attached.");
            if (attachedApplicationMenu is not null) throw new InvalidOperationException("An application guest menu is already attached.");
            menu.Attachment = menu.Service.Menus.AttachApplication(menu.Root);
            attachedApplicationMenu = menu;
            menu.ReleaseAttachmentOwnership = () => attachedApplicationMenu = null;
            return true;
        });
        Add(endpoints, "menu.update", json.MenuUpdateRequest, json.Boolean, (r, c) =>
        {
            var menu = Resources(c).Get<GuestMenu>(r.Token);
            if (!menu.Items.TryGetValue(r.ItemId, out var item)) throw new ArgumentException("Unknown menu item.");
            var image = r.ImageToken is null ? null : Resources(c).Get<PixelBuffer>(r.ImageToken);
            var resources = Resources(c);
            var state = new MenuItemOptions { Text = ValidateText(r.Text, 4096), Enabled = r.Enabled,
                Checked = r.Checked, CheckOnActivate = r.CheckOnActivate, Shortcut = ConvertShortcut(r.Shortcut), Icon = image, Action = Defined(r.Action), About = ConvertAbout(r.About, c) };
            var previous = resources.Resize(r.Token, menu.ImageBytes(item, state));
            try { item.Update(state); }
            catch { resources.Resize(r.Token, previous); throw; }
            return true;
        });
        endpoints.AddStream(Prefix + "menu.events", json.ResourceRequest, json.MenuActivation, MenuEvents);
    }

    private static Shortcut? ConvertShortcut(MenuShortcutSpec? spec) => spec is null ? null : new Shortcut(spec.Key, spec.Modifiers);
    private AboutMetadata? ConvertAbout(GuestAboutMetadata? spec, EndpointContext context)
    {
        if (spec is null) return null;
        ArgumentNullException.ThrowIfNull(spec.Authors);
        return new AboutMetadata { Name = spec.Name, Version = spec.Version, ShortVersion = spec.ShortVersion,
            Authors = spec.Authors, Comments = spec.Comments, Copyright = spec.Copyright, License = spec.License,
            Website = spec.Website, WebsiteLabel = spec.WebsiteLabel, Credits = spec.Credits,
            Icon = spec.IconToken is null ? null : Resources(context).Get<PixelBuffer>(spec.IconToken) };
    }

    private GuestMenu BuildGuestMenu(IDesktopServices service, MenuItemSpec[] items, EndpointContext context)
    {
        var menu = new GuestMenu(service, ReleaseService);
        try { menu.Root.SetItems(BuildMenuNodes(menu, items, context, 0, new HashSet<string>(StringComparer.Ordinal))); return menu; }
        catch { service.Menus.ReleaseDetached([menu.Root, .. menu.Items.Values]); throw; }
    }

    private MenuNode[] BuildMenuNodes(GuestMenu menu, MenuItemSpec[] items, EndpointContext context, int initialDepth,
        IReadOnlySet<string> unavailable)
    {
        ArgumentNullException.ThrowIfNull(items);
        MenuNode Build(MenuItemSpec spec, int depth)
        {
            ArgumentNullException.ThrowIfNull(spec);
            if (menu.Items.Count >= 256 || depth > 8) throw new ArgumentException("A guest menu exceeds its size or depth limit.");
            ValidateText(spec.Id, 128); ValidateText(spec.Text, 4096);
            if (spec.Id.Length == 0 || menu.Items.ContainsKey(spec.Id) || unavailable.Contains(spec.Id)) throw new ArgumentException("Menu item IDs must be nonempty and unique.");
            if (spec.Separator && (spec.ImageToken is not null || spec.Children is not null || spec.Action != MenuAction.None || spec.Shortcut is not null || spec.Checked || spec.CheckOnActivate || spec.About is not null))
                throw new ArgumentException("Separators cannot contain icons, children, actions, shortcuts or check state.");
            var state = new MenuItemOptions { Text = spec.Text, Enabled = spec.Enabled, Checked = spec.Checked, CheckOnActivate = spec.CheckOnActivate,
                Shortcut = ConvertShortcut(spec.Shortcut), Icon = spec.ImageToken is null ? null : Resources(context).Get<PixelBuffer>(spec.ImageToken),
                Action = Defined(spec.Action), About = ConvertAbout(spec.About, context) };
            var node = spec.Separator ? menu.Service.Menus.CreateSeparator() : spec.Children is null
                ? menu.Service.Menus.CreateItem(state) : menu.Service.Menus.CreateSubmenu(spec.Text);
            menu.Items.Add(spec.Id, node);
            if (spec.Children is not null)
            {
                node.Update(state);
                node.SetItems(spec.Children.Select(child => Build(child, depth + 1)).ToArray());
            }
            return node;
        }
        return items.Select(item => Build(item, initialDepth)).ToArray();
    }

    private async IAsyncEnumerable<MenuActivation> MenuEvents(ResourceRequest request, EndpointContext context,
        [EnumeratorCancellation] CancellationToken token)
    {
        using var events = new BoundedEvents<MenuActivation>();
        GuestMenu? menu = null;
        var detached = false;
        void Activated(MenuNode node)
        {
            var pair = menu!.Items.FirstOrDefault(pair => ReferenceEquals(pair.Value, node));
            if (pair.Key is not null) events.Publish(new(pair.Key));
        }
        void Detach()
        {
            if (detached) return;
            detached = true;
            menu!.Service.Menus.Activated -= Activated; menu.Closed -= Detach; events.Dispose();
        }
        await OnUi(context, token, () =>
        {
            menu = Resources(context).Get<GuestMenu>(request.Token);
            menu.Service.Menus.Activated += Activated; menu.Closed += Detach; return true;
        }).ConfigureAwait(false);
        try { await foreach (var item in events.Read(token).ConfigureAwait(false)) yield return item; }
        finally { await Session.Dispatcher.InvokeSystemAsync(() => { Detach(); return true; }).ConfigureAwait(false); }
    }

    private sealed class GuestMenu(IDesktopServices service, Func<IDesktopServices, Task> release) : IDisposable, IGuestResourceCleanup
    {
        public IDesktopServices Service { get; } = service;
        public MenuRoot Root { get; } = service.Menus.CreateMenu();
        public Task Cleanup { get; private set; } = Task.CompletedTask;
        public Dictionary<string, MenuNode> Items { get; } = new(StringComparer.Ordinal);
        public RetiredMenuGraph? Retired { get; set; }
        public MenuAttachment? Attachment { get; set; }
        public Action? ReleaseAttachmentOwnership { get; set; }
        public event Action? Closed;
        public int ImageBytes(MenuNode? replacing = null, MenuItemOptions? replacement = null) =>
            Items.Values.SelectMany(item => MenuStateImages(ReferenceEquals(item, replacing) ? replacement! : item.State))
                .Concat(Service.Menus.GetRetainedImages(Root)).Concat(RetiredImages(Service.Menus, Retired))
                .Distinct().Sum(image => image.Pixels.Length);
        public void Dispose()
        {
            try { Closed?.Invoke(); Attachment?.Dispose(); }
            finally { ReleaseAttachmentOwnership?.Invoke(); ReleaseAttachmentOwnership = null; Cleanup = release(Service); }
        }
    }

    private void RegisterTray(EndpointRegistry endpoints)
    {
        Add(endpoints, "tray.create", json.TrayCreateRequest, json.ResourceToken, (r, c) =>
        {
            var image = r.ImageToken is null ? null : Resources(c).Get<PixelBuffer>(r.ImageToken);
            var service = CreateServices();
            try
            {
                Defined(r.MenuPolicy);
                RequireService(service.SupportedCapabilities.Tray, "Tray icons");
                var menu = r.Menu is null ? null : BuildGuestMenu(service, r.Menu, c);
                var tooltip = ValidateText(r.Tooltip, 1024);
                var icon = service.CreateTrayIcon(new() { Tooltip = tooltip, Icon = image, Menu = menu?.Root, MenuPolicy = r.MenuPolicy });
                if (r.MenuPolicy != TrayMenuPolicy.ContextOnly && (icon is not IInteractiveDesktopTrayIcon interactive || !interactive.InteractionCapabilities.ClickMenuPolicy))
                    throw new NotSupportedException("Tray click menu policy is unavailable.");
                var tray = new GuestTray(service, icon, tooltip, image, menu, ReleaseService);
                return new(Resources(c).Add(tray, tray.ImageBytes(), tray));
            }
            catch { _ = ReleaseService(service); throw; }
        });
        Add(endpoints, "tray.update", json.TrayUpdateRequest, json.Boolean, (r, c) =>
        {
            var tray = Resources(c).Get<GuestTray>(r.Token);
            var tooltip = ValidateText(r.Tooltip, 1024);
            tray.Icon.Update(tooltip, tray.MenuAttached ? tray.Menu?.Root : null); tray.Tooltip = tooltip; return true;
        });
        Add(endpoints, "tray.visible", json.TrayVisibilityRequest, json.Boolean, (r, c) =>
        { Resources(c).Get<GuestTray>(r.Token).Icon.SetVisible(r.Visible); return true; });
        Add(endpoints, "tray.image", json.TrayImageRequest, json.Boolean, (r, c) =>
        {
            var resources = Resources(c);
            var tray = resources.Get<GuestTray>(r.Token);
            var image = resources.Get<PixelBuffer>(r.ImageToken);
            var previous = resources.Resize(r.Token, tray.ImageBytes(icon: image));
            try { tray.Icon.SetIcon(image); tray.Image = image; }
            catch { resources.Resize(r.Token, previous); throw; }
            return true;
        });
        Add(endpoints, "tray.rectangle", json.ResourceRequest, json.TrayRectangle,
            (r, c) => Resources(c).Get<GuestTray>(r.Token).Icon.GetRectangle()!);
        endpoints.AddStream(Prefix + "tray.events", json.ResourceRequest, json.TrayEvent, TrayEvents);
        RegisterTrayInteractions(endpoints);
    }

    private async IAsyncEnumerable<TrayEvent> TrayEvents(ResourceRequest request, EndpointContext context,
        [EnumeratorCancellation] CancellationToken token)
    {
        using var events = new BoundedEvents<TrayEvent>();
        void Activated(TrayActivation activation) => events.Publish(new(activation));
        GuestTray? tray = null;
        var detached = false;
        void Detach()
        {
            if (detached) return;
            detached = true;
            tray!.Icon.Activated -= Activated; tray.Closed -= Detach; events.Dispose();
        }
        await OnUi(context, token, () =>
        {
            tray = Resources(context).Get<GuestTray>(request.Token);
            tray.Icon.Activated += Activated; tray.Closed += Detach; return true;
        }).ConfigureAwait(false);
        try { await foreach (var item in events.Read(token).ConfigureAwait(false)) yield return item; }
        finally { await Session.Dispatcher.InvokeSystemAsync(() => { Detach(); return true; }).ConfigureAwait(false); }
    }

    private sealed class GuestTray(IDesktopServices service, IDesktopTrayIcon icon, string tooltip, PixelBuffer? image, GuestMenu? menu,
        Func<IDesktopServices, Task> release) : IDisposable, IGuestResourceCleanup
    {
        public IDesktopServices Service { get; } = service;
        public IDesktopTrayIcon Icon { get; } = icon;
        public GuestMenu? Menu { get; set; } = menu;
        public RetiredMenuGraph? Retired { get; set; }
        public string Tooltip { get; set; } = tooltip;
        public PixelBuffer? Image { get; set; } = image;
        public bool MenuAttached { get; set; } = menu is not null;
        public Task Cleanup { get; private set; } = Task.CompletedTask;
        public int ImageBytes(MenuNode? replacing = null, MenuItemOptions? replacement = null, PixelBuffer? icon = null) =>
            (Menu?.Items.Values.SelectMany(item => MenuStateImages(ReferenceEquals(item, replacing) ? replacement! : item.State))
                ?? Enumerable.Empty<PixelBuffer>()).Concat(Menu is null ? [] : Service.Menus.GetRetainedImages(Menu.Root))
                .Concat(RetiredImages(Service.Menus, Menu?.Retired)).Concat(RetiredImages(Service.Menus, Retired))
                .Concat((icon ?? Image) is { } pixels ? [pixels] : [])
                .Distinct().Sum(value => value.Pixels.Length);
        public event Action? Closed;
        public void Dispose() { try { Closed?.Invoke(); Icon.Dispose(); } finally { Cleanup = release(Service); } }
    }
}
