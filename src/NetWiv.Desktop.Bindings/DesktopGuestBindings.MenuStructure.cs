using NetWiv.Desktop.Services;

namespace NetWiv.Desktop.Bindings;

public sealed partial class DesktopGuestBindings
{
    private sealed record RetiredMenuGraph(MenuRoot Root, MenuContainer[] Objects, PixelBuffer[] Images);

    private void RegisterMenuStructure(EndpointRegistry endpoints)
    {
        Add(endpoints, "menu.setItems", json.MenuSetItemsRequest, json.Boolean, (r, c) =>
            ReplaceMenuItems(c, r.Token, r.ParentId, r.Items, null));
        Add(endpoints, "menu.insert", json.MenuInsertRequest, json.Boolean, (r, c) =>
            ReplaceMenuItems(c, r.Token, r.ParentId, r.Items, r.Index));
        Add(endpoints, "menu.remove", json.MenuRemoveRequest, json.Boolean, (r, c) =>
        {
            var resources = Resources(c); var menu = resources.Get<GuestMenu>(r.Token);
            ReclaimMenu(menu); resources.Resize(r.Token, menu.ImageBytes());
            if (!menu.Items.TryGetValue(r.ItemId, out var item)) throw new ArgumentException("Unknown menu item.");
            var parent = new MenuContainer[] { menu.Root }.Concat(menu.Items.Values.Where(node => node.IsSubmenu))
                .Single(container => container.Items.Contains(item));
            var removed = Descendants(item).ToArray();
            parent.SetItems(parent.Items.Where(node => !ReferenceEquals(node, item)).ToArray());
            foreach (var pair in menu.Items.Where(pair => removed.Contains(pair.Value)).ToArray()) menu.Items.Remove(pair.Key);
            menu.Retired = Retire(menu.Service.Menus, menu.Root, removed);
            resources.Resize(r.Token, menu.ImageBytes()); return true;
        });
        Add(endpoints, "menu.reorder", json.MenuReorderRequest, json.Boolean, (r, c) =>
        {
            var resources = Resources(c); var menu = resources.Get<GuestMenu>(r.Token);
            ReclaimMenu(menu); resources.Resize(r.Token, menu.ImageBytes());
            var (parent, _) = MenuParent(menu, r.ParentId);
            ArgumentNullException.ThrowIfNull(r.ItemIds);
            if (r.ItemIds.Length != parent.Items.Count || r.ItemIds.Distinct(StringComparer.Ordinal).Count() != r.ItemIds.Length)
                throw new ArgumentException("Reorder requires every direct child exactly once.");
            var ordered = r.ItemIds.Select(id => menu.Items.TryGetValue(id, out var node) && parent.Items.Contains(node)
                ? node : throw new ArgumentException("Reorder contains an unknown direct child.")).ToArray();
            parent.SetItems(ordered); return true;
        });
        Add(endpoints, "tray.setMenu", json.TraySetMenuRequest, json.Boolean, (r, c) =>
        {
            var resources = Resources(c); var tray = resources.Get<GuestTray>(r.Token);
            if (tray.Retired is { } retired)
            {
                if (!tray.Service.Menus.TryReleaseDetached(retired.Objects)) throw new InvalidOperationException("A native popup still owns the previous menu graph.");
                tray.Retired = null;
            }
            resources.Resize(r.Token, tray.ImageBytes());
            GuestMenu? next = null;
            var previousBytes = tray.ImageBytes();
            try
            {
                next = r.Items is null ? null : BuildGuestMenu(tray.Service, r.Items, c);
                var reserved = MenuImages(tray.Menu).Concat(MenuImages(next)).Concat(tray.Image is { } icon ? [icon] : []).Distinct().Sum(image => image.Pixels.Length);
                resources.Resize(r.Token, reserved);
                tray.Icon.Update(tray.Tooltip, next?.Root);
            }
            catch
            {
                if (next is not null) tray.Service.Menus.ReleaseDetached([next.Root, .. next.Items.Values]);
                resources.Resize(r.Token, previousBytes); throw;
            }
            var previous = tray.Menu;
            tray.Menu = next; tray.MenuAttached = next is not null;
            if (previous is not null) tray.Retired = Retire(tray.Service.Menus, previous.Root, [previous.Root, .. previous.Items.Values]);
            resources.Resize(r.Token, tray.ImageBytes()); return true;
        });
    }

    private bool ReplaceMenuItems(EndpointContext context, string token, string? parentId, MenuItemSpec[] specs, int? index)
    {
        var resources = Resources(context); var menu = resources.Get<GuestMenu>(token);
        ReclaimMenu(menu); resources.Resize(token, menu.ImageBytes());
        var (parent, depth) = MenuParent(menu, parentId);
        if (index is { } insertion && (insertion < 0 || insertion > parent.Items.Count)) throw new ArgumentOutOfRangeException(nameof(index));
        var removed = index is null ? parent.Items.SelectMany(Descendants).ToArray() : [];
        var unavailable = menu.Items.Where(pair => !removed.Contains(pair.Value)).Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal);
        var created = new GuestMenu(menu.Service, _ => Task.CompletedTask);
        var previousBytes = menu.ImageBytes();
        try
        {
            var nodes = BuildMenuNodes(created, specs, context, depth, unavailable);
            if (unavailable.Count + created.Items.Count > 256) throw new ArgumentException("A guest menu exceeds its size limit.");
            var combined = MenuImages(menu).Concat(MenuImages(created)).Distinct().Sum(image => image.Pixels.Length);
            resources.Resize(token, combined);
            var desired = index is { } at ? parent.Items.Take(at).Concat(nodes).Concat(parent.Items.Skip(at)).ToArray() : nodes;
            parent.SetItems(desired);
        }
        catch
        {
            menu.Service.Menus.ReleaseDetached([created.Root, .. created.Items.Values]);
            resources.Resize(token, previousBytes); throw;
        }
        // The temporary root never contains the new nodes; only the owning parent is published.
        menu.Service.Menus.ReleaseDetached(created.Root);
        foreach (var pair in menu.Items.Where(pair => removed.Contains(pair.Value)).ToArray()) menu.Items.Remove(pair.Key);
        foreach (var pair in created.Items) menu.Items.Add(pair.Key, pair.Value);
        if (removed.Length != 0) menu.Retired = Retire(menu.Service.Menus, menu.Root, removed);
        resources.Resize(token, menu.ImageBytes()); return true;
    }

    private static IEnumerable<MenuNode> Descendants(MenuNode node) => new[] { node }.Concat(node.Items.SelectMany(Descendants));
    private static IEnumerable<PixelBuffer> MenuStateImages(MenuItemOptions state)
    {
        if (state.Icon is { } icon) yield return icon;
        if (state.About?.Icon is { } aboutIcon) yield return aboutIcon;
    }
    private static IEnumerable<PixelBuffer> MenuImages(GuestMenu? menu) => menu is null ? [] : menu.Items.Values.SelectMany(node => MenuStateImages(node.State))
        .Concat(menu.Service.Menus.GetRetainedImages(menu.Root));
    private static IEnumerable<PixelBuffer> RetiredImages(DesktopMenus menus, RetiredMenuGraph? retired) => retired is null ? []
        : retired.Images.Concat(menus.GetRetainedImages(retired.Root));
    private static RetiredMenuGraph? Retire(DesktopMenus menus, MenuRoot root, MenuContainer[] objects)
    {
        var images = objects.OfType<MenuNode>().SelectMany(node => MenuStateImages(node.State)).Concat(menus.GetRetainedImages(root)).Distinct().ToArray();
        return menus.TryReleaseDetached(objects) ? null : new(root, objects, images);
    }
    private static void ReclaimMenu(GuestMenu menu)
    {
        if (menu.Retired is not { } retired) return;
        if (!menu.Service.Menus.TryReleaseDetached(retired.Objects)) throw new InvalidOperationException("A native popup still owns the previous menu graph.");
        menu.Retired = null;
    }
    private static (MenuContainer Parent, int Depth) MenuParent(GuestMenu menu, string? id)
    {
        if (id is null) return (menu.Root, 0);
        if (!menu.Items.TryGetValue(id, out var wanted) || !wanted.IsSubmenu) throw new ArgumentException("The parent must be an owned submenu.");
        int Find(MenuContainer parent, int depth)
        {
            foreach (var node in parent.Items)
            {
                if (ReferenceEquals(node, wanted)) return depth + 1;
                if (node.IsSubmenu && Find(node, depth + 1) is var found && found >= 0) return found;
            }
            return -1;
        }
        return (wanted, Find(menu.Root, 0));
    }
}
