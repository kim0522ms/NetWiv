using System.Runtime.CompilerServices;
using NetWiv.Desktop.Services;

namespace NetWiv.Desktop.Bindings;

public sealed partial class DesktopGuestBindings
{
    private void RegisterTrayInteractions(EndpointRegistry endpoints)
    {
        Add(endpoints, "menu.capabilities", json.ResourceRequest, json.MenuCapabilityInfo, (r, c) =>
        {
            var menu = Resources(c).Get<GuestMenu>(r.Token);
            return new(menu.Service.Menus.SupportsPopup, menu.Service.Menus.SupportsApplicationMenu,
                menu.Service.Menus.SupportedActions.Order().ToArray());
        });
        Add(endpoints, "menu.popup", json.MenuPopupRequest, json.Boolean, (r, c) =>
        {
            var menu = Resources(c).Get<GuestMenu>(r.Token);
            var parent = Target(c, r.WindowId).Host as INativeWindowHandle
                ?? throw new NotSupportedException("The popup parent has no native window.");
            menu.Service.Menus.Popup(menu.Root, parent, r.Position); return true;
        });
        Add(endpoints, "tray.interactionCapabilities", json.ResourceRequest, json.TrayInteractionCapabilities, (r, c) =>
            Resources(c).Get<GuestTray>(r.Token).Icon is IInteractiveDesktopTrayIcon interactive
                ? interactive.InteractionCapabilities : new(false, false, false, false, false));
        Add(endpoints, "tray.menuPolicy", json.TrayMenuPolicyRequest, json.Boolean, (r, c) =>
        {
            Defined(r.Policy);
            var icon = InteractiveTray(Resources(c).Get<GuestTray>(r.Token));
            RequireService(icon.InteractionCapabilities.ClickMenuPolicy, "Tray menu policies");
            icon.SetMenuPolicy(r.Policy); return true;
        });
        Add(endpoints, "tray.menuAttached", json.TrayMenuAttachedRequest, json.Boolean, (r, c) =>
        {
            var tray = Resources(c).Get<GuestTray>(r.Token);
            if (r.Attached && tray.Menu is null) throw new NotSupportedException("No menu was declared when this tray was created.");
            tray.Icon.Update(tray.Tooltip, r.Attached ? tray.Menu?.Root : null); tray.MenuAttached = r.Attached; return true;
        });
        Add(endpoints, "tray.menuUpdate", json.MenuUpdateRequest, json.Boolean, (r, c) =>
        {
            var resources = Resources(c);
            var tray = resources.Get<GuestTray>(r.Token);
            if (tray.Menu is null || !tray.Menu.Items.TryGetValue(r.ItemId, out var item)) throw new ArgumentException("Unknown tray menu item.");
            var image = r.ImageToken is null ? null : resources.Get<PixelBuffer>(r.ImageToken);
            var state = new MenuItemOptions { Text = ValidateText(r.Text, 4096), Enabled = r.Enabled, Checked = r.Checked, CheckOnActivate = r.CheckOnActivate,
                Shortcut = ConvertShortcut(r.Shortcut), Icon = image, Action = Defined(r.Action), About = ConvertAbout(r.About, c) };
            var previous = resources.Resize(r.Token, tray.ImageBytes(item, state));
            try { item.Update(state); }
            catch { resources.Resize(r.Token, previous); throw; }
            return true;
        });
        endpoints.AddStream(Prefix + "tray.pointerEvents", json.ResourceRequest, json.TrayPointerEvent, TrayPointerEvents);
        endpoints.AddStream(Prefix + "tray.menuEvents", json.ResourceRequest, json.MenuActivation, TrayMenuEvents);
    }
    private static IInteractiveDesktopTrayIcon InteractiveTray(GuestTray tray) => tray.Icon as IInteractiveDesktopTrayIcon
        ?? throw new NotSupportedException("Native tray pointer interactions are unavailable.");

    private async IAsyncEnumerable<TrayPointerEvent> TrayPointerEvents(ResourceRequest request, EndpointContext context,
        [EnumeratorCancellation] CancellationToken token)
    {
        using var events = new BoundedEvents<TrayPointerEvent>();
        GuestTray? tray = null;
        IInteractiveDesktopTrayIcon? icon = null;
        var detached = false;
        void Detach()
        {
            if (detached) return;
            detached = true;
            icon!.PointerEvent -= events.Publish; tray!.Closed -= Detach; events.Dispose();
        }
        await OnUi(context, token, () =>
        {
            tray = Resources(context).Get<GuestTray>(request.Token); icon = InteractiveTray(tray);
            var capabilities = icon.InteractionCapabilities;
            RequireService(capabilities.PointerButtons || capabilities.PointerTracking || capabilities.KeyboardActivation, "Tray pointer events");
            icon.PointerEvent += events.Publish; tray.Closed += Detach; return true;
        }).ConfigureAwait(false);
        try { await foreach (var item in events.Read(token).ConfigureAwait(false)) yield return item; }
        finally { await Session.Dispatcher.InvokeSystemAsync(() => { Detach(); return true; }).ConfigureAwait(false); }
    }
    private async IAsyncEnumerable<MenuActivation> TrayMenuEvents(ResourceRequest request, EndpointContext context,
        [EnumeratorCancellation] CancellationToken token)
    {
        using var events = new BoundedEvents<MenuActivation>();
        GuestTray? tray = null;
        var detached = false;
        void Activated(MenuNode node)
        {
            var pair = tray!.Menu?.Items.FirstOrDefault(item => ReferenceEquals(item.Value, node)) ?? default;
            if (pair.Key is not null) events.Publish(new(pair.Key));
        }
        void Detach()
        {
            if (detached) return;
            detached = true;
            tray!.Service.Menus.Activated -= Activated; tray.Closed -= Detach; events.Dispose();
        }
        await OnUi(context, token, () =>
        {
            tray = Resources(context).Get<GuestTray>(request.Token);
            if (tray.Menu is null) throw new NotSupportedException("No menu was declared when this tray was created.");
            tray.Service.Menus.Activated += Activated; tray.Closed += Detach; return true;
        }).ConfigureAwait(false);
        try { await foreach (var item in events.Read(token).ConfigureAwait(false)) yield return item; }
        finally { await Session.Dispatcher.InvokeSystemAsync(() => { Detach(); return true; }).ConfigureAwait(false); }
    }
}
