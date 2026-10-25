namespace NetWiv.Desktop.Bindings;

public sealed partial class DesktopGuestBindings
{
    private readonly Dictionary<DesktopWindow, HashSet<string>> childReservations = [];

    private void RegisterViews(EndpointRegistry endpoints)
    {
        AddAsync(endpoints, "window.create", json.WindowCreateRequest, json.CreatedWindow, async (r, c) =>
        {
            ValidateCreationId(r.WindowId);
            if (!Allowed(c, r.WindowId)) throw new UnauthorizedAccessException("Creating this window requires configured window access.");
            if (r.Width is <= 0 or > 32768 || r.Height is <= 0 or > 32768) throw new ArgumentOutOfRangeException(nameof(r));
            var window = await Session.CreateWindowAsync(new()
            {
                Id = r.WindowId, Title = ValidateText(r.Title, 4096), Width = r.Width, Height = r.Height, Visible = r.Visible,
                InitiallyFocused = r.InitiallyFocused, Focusable = r.Focusable
            }, CreationOptions(r.Url)).ConfigureAwait(false);
            return new(window.Id, window.WebViewId);
        });
        Add(endpoints, "webview.list", json.WindowTarget, json.WebViewIdentityArray, (r, c) =>
            Target(c, r.WindowId).WebViews.Where(view => !view.IsClosed).Select(Identity).ToArray());
        AddAsync(endpoints, "webview.create", json.WebViewCreateRequest, json.WebViewIdentity, async (r, c) =>
        {
            ValidateCreationId(r.WebViewId);
            var parent = Target(c, r.WindowId);
            var browser = CreationOptions(r.Url);
            ReserveChild(parent, r.WebViewId);
            try { return Identity(await parent.CreateWebViewAsync(r.WebViewId, browser, r.Bounds, r.InitiallyFocused).ConfigureAwait(false)); }
            finally { await ReleaseChild(parent, r.WebViewId).ConfigureAwait(false); }
        });
        Mutate(endpoints, "webview.bounds", json.WebViewBoundsRequest, (r, c) =>
            WithView(c, r.WindowId, r.WebViewId, view => view.SetBoundsAsync(r.Bounds)));
        Mutate(endpoints, "webview.visible", json.WebViewFlagRequest, (r, c) =>
            WithView(c, r.WindowId, r.WebViewId, view => view.SetVisibleAsync(r.Value)));
        Mutate(endpoints, "webview.reparent", json.WebViewReparentRequest, (r, c) => WithView(c, r.WindowId, r.WebViewId, async view =>
        {
            var destination = Target(c, r.DestinationWindowId);
            if (view.IsPrimary) throw new NotSupportedException("The primary WebView cannot be reparented.");
            if (ReferenceEquals(view.Parent, destination)) { await view.SetBoundsAsync(r.Bounds, view.Lifetime).ConfigureAwait(false); return; }
            ReserveChild(destination, view.Id);
            try { await view.ReparentAsync(destination, r.Bounds, view.Lifetime).ConfigureAwait(false); }
            finally { await ReleaseChild(destination, view.Id).ConfigureAwait(false); }
        }));
        Mutate(endpoints, "webview.close", json.WebViewTarget, (r, c) =>
            WithView(c, r.WindowId, r.WebViewId, view => view.CloseAsync(view.Lifetime)));
    }

    private DesktopWebView View(EndpointContext context, string? window, string? view = null)
    {
        if (window is not null && view is not null) throw new ArgumentException("Specify a window or a WebView, not both.");
        var result = window is not null ? Target(context, window).WebView : Session.GetWebView(view ?? context.WebViewId);
        Target(context, result.Parent.Id);
        if (result.IsClosed) throw new ObjectDisposedException(nameof(DesktopWebView));
        return result;
    }

    private async ValueTask WithView(EndpointContext context, string? window, string? view,
        Func<DesktopWebView, ValueTask> action)
    {
        var selected = View(context, window, view);
        var ownership = selected.CaptureOwnership();
        Target(context, ownership.Parent.Id);
        using var guard = UiExecutionContext.Constrain(() => SelectionCurrent(ownership), ownership.Lifetime);
        await action(selected).ConfigureAwait(false);
    }
    private async ValueTask<T> WithView<T>(EndpointContext context, string? window, string? view,
        Func<DesktopWebView, ValueTask<T>> action)
    {
        var selected = View(context, window, view);
        var ownership = selected.CaptureOwnership();
        Target(context, ownership.Parent.Id);
        using var guard = UiExecutionContext.Constrain(() => SelectionCurrent(ownership), ownership.Lifetime);
        return await action(selected).ConfigureAwait(false);
    }
    private bool SelectionCurrent(WebViewOwnershipAdmission ownership) => ownership.IsCurrent
        && ReferenceEquals(Session.GetWebView(ownership.WebView.Id), ownership.WebView);

    private static WebViewIdentity Identity(DesktopWebView view) => new(view.Id, view.Parent.Id, view.IsPrimary);
    private WebViewOptions CreationOptions(string? url) => options.CreationWebView with
    { Source = url is null ? options.CreationWebView.Source : NavigationUrl(url) };
    private static Uri NavigationUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.UserInfo.Length != 0
            || uri.Scheme is not ("https" or "http" or "netwiv"))
            throw new ArgumentException("Navigation requires an http, https or netwiv URL without credentials.");
        return uri;
    }
    private static void ValidateCreationId(string id)
    {
        ValidateText(id, 128);
        if (id.Length == 0 || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
            throw new ArgumentException("Created IDs require ASCII letters, digits, '.', '_' or '-'.");
    }
    private void ReserveChild(DesktopWindow parent, string id)
    {
        var occupied = parent.WebViews.Where(view => !view.IsPrimary && !view.IsClosed).Select(view => view.Id).ToHashSet(StringComparer.Ordinal);
        if (childReservations.TryGetValue(parent, out var pending)) occupied.UnionWith(pending);
        if (occupied.Contains(id)) throw new ArgumentException("The child WebView ID is already in use.");
        if (occupied.Count >= 32) throw new InvalidOperationException("The parent child-view limit was reached.");
        if (pending is null) childReservations.Add(parent, pending = new(StringComparer.Ordinal));
        pending.Add(id);
    }
    private async ValueTask ReleaseChild(DesktopWindow parent, string id) =>
        await Session.Dispatcher.InvokeSystemAsync(() =>
        {
            if (childReservations.TryGetValue(parent, out var pending))
            {
                pending.Remove(id);
                if (pending.Count == 0) childReservations.Remove(parent);
            }
            return true;
        }).ConfigureAwait(false);
}
