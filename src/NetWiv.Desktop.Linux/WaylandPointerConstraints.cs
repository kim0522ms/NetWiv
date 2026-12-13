using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NetWiv.Desktop.Linux;

/// <summary>One registry on GTK's own Wayland connection. GDK dispatches its events.</summary>
internal sealed unsafe partial class WaylandPointerConstraints(LinuxDesktopBackend owner) : IDisposable
{
    private const string Client = "libwayland-client.so.0";
    private const string Gdk = "libgdk-3.so.0";
    private const string WebKit = "libwebkit2gtk-4.1.so.0";
    private const string Protocol = "zwp_pointer_constraints_v1";
    private nint registry, root;
    private uint global;
    private volatile nint manager;
    internal bool Available => manager != 0;

    internal static WaylandPointerConstraints? Connect(LinuxDesktopBackend owner)
    {
        if (!NativeLibrary.TryLoad(Client, out var library)) return null;
        var binding = new WaylandPointerConstraints(owner);
        try
        {
            if (!NativeLibrary.TryGetExport(library, "wl_registry_interface", out var registryType)) return null;
            var display = gdk_wayland_display_get_wl_display(FeatureNative.gdk_display_get_default());
            if (display == 0 || webkit_pointer_lock_permission_request_get_type() == 0) return null;
            nint id = 0;
            binding.registry = wl_proxy_marshal_array_constructor_versioned(display, 1, &id, registryType, 1);
            if (binding.registry == 0) return null;
            binding.root = GCHandle.ToIntPtr(GCHandle.Alloc(binding));
            // Probe once, before entering GTK's main loop. Later global changes arrive
            // through the normal GDK event source, without a competing display reader.
            if (wl_proxy_add_listener(binding.registry, RegistryListener, binding.root) != 0 || wl_display_roundtrip(display) < 0)
            {
                binding.Dispose();
                return null;
            }
            return binding;
        }
        catch (EntryPointNotFoundException) { binding.Dispose(); return null; }
        catch { binding.Dispose(); throw; }
        finally { NativeLibrary.Free(library); }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Added(nint data, nint registry, uint name, nint type, uint version)
    {
        var binding = (WaylandPointerConstraints)GCHandle.FromIntPtr(data).Target!;
        if (version == 0 || binding.Available || Native.Utf8(type) != Protocol) return;
        nint* args = stackalloc nint[] { (nint)name, type, 1, 0 };
        binding.global = name;
        binding.manager = wl_proxy_marshal_array_constructor_versioned(registry, 0, args, ManagerType, 1);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Removed(nint data, nint registry, uint name)
    {
        var binding = (WaylandPointerConstraints)GCHandle.FromIntPtr(data).Target!;
        if (binding.global != name || !binding.Available) return;
        binding.ReleaseManager();
    }

    private void ReleaseManager()
    {
        var previous = manager;
        manager = 0;
        owner.ReleaseConfinements();
        Destroy(previous);
    }

    internal static nint CurrentPointer(nint seat)
    {
        if (seat == 0) return 0;
        var device = InteractionNative.gdk_seat_get_pointer(seat);
        return device == 0 ? 0 : gdk_wayland_device_get_wl_pointer(device);
    }

    internal nint Confine(nint window, nint pointer, nint data)
    {
        var surface = gdk_wayland_window_get_wl_surface(window);
        if (surface == 0 || pointer == 0) throw new NotSupportedException("A live Wayland surface and pointer are required.");
        // confine_pointer(new_id, surface, pointer, null region = entire input region, lifetime = oneshot).
        nint* args = stackalloc nint[] { 0, surface, pointer, 0, 1 };
        var proxy = wl_proxy_marshal_array_constructor_versioned(manager, 2, args, ConfinedType, 1);
        if (proxy == 0) throw new InvalidOperationException("Wayland could not create a pointer constraint.");
        if (wl_proxy_add_listener(proxy, ConfinementListener, data) == 0) return proxy;
        Destroy(proxy);
        throw new InvalidOperationException("Wayland could not install the confinement listener.");
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Confined(nint data, nint proxy) => LinuxWindow.PointerConstraintChanged(data, proxy, true);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Unconfined(nint data, nint proxy) => LinuxWindow.PointerConstraintChanged(data, proxy, false);

    internal static void Destroy(nint proxy)
    {
        wl_proxy_marshal_array(proxy, 0, null);
        wl_proxy_destroy(proxy);
    }

    public void Dispose()
    {
        if (Available) ReleaseManager();
        if (registry != 0) { wl_proxy_destroy(registry); registry = 0; }
        if (root != 0) { GCHandle.FromIntPtr(root).Free(); root = 0; }
    }

    // wl_interface, wl_message and listener tables must outlive every proxy.
    // v1 opcode order follows pointer-constraints-unstable-v1.xml.
    private readonly record struct Message(nint Name, nint Signature, nint Types);
    private readonly record struct Interface(nint Name, int Version, int MethodCount, nint Methods, int EventCount, nint Events);
    private static nint Table<T>(params T[] items) where T : unmanaged
    {
        var memory = RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(WaylandPointerConstraints), checked(items.Length * sizeof(T)));
        items.CopyTo(new Span<T>((void*)memory, items.Length));
        return memory;
    }
    private static nint Text(string text) => Table(System.Text.Encoding.ASCII.GetBytes(text + '\0'));
    private static readonly nint RegistryListener = Table<nint>(
        (nint)(delegate* unmanaged[Cdecl]<nint, nint, uint, nint, uint, void>)&Added,
        (nint)(delegate* unmanaged[Cdecl]<nint, nint, uint, void>)&Removed);
    private static readonly nint ConfinementListener = Table<nint>(
        (nint)(delegate* unmanaged[Cdecl]<nint, nint, void>)&Confined,
        (nint)(delegate* unmanaged[Cdecl]<nint, nint, void>)&Unconfined);
    private static readonly Message Destructor = new(Text("destroy"), Text(""), 0);
    private static readonly nint ConfinedType = Table(new Interface(Text("zwp_confined_pointer_v1"), 1,
        2, Table(Destructor, new Message(Text("set_region"), Text("?o"), Table<nint>(0))),
        2, Table(new Message(Text("confined"), Text(""), 0), new Message(Text("unconfined"), Text(""), 0))));
    private static readonly nint ManagerType = Table(new Interface(Text(Protocol), 1, 3, Table(
        Destructor, new Message(Text("lock_pointer"), Text("noo?ou"), Table<nint>(0, 0, 0, 0, 0)),
        new Message(Text("confine_pointer"), Text("noo?ou"), Table<nint>(ConfinedType, 0, 0, 0, 0))), 0, 0));

    [LibraryImport(Client)] private static partial nint wl_proxy_marshal_array_constructor_versioned(nint proxy, uint opcode, nint* args, nint type, uint version);
    [LibraryImport(Client)] private static partial void wl_proxy_marshal_array(nint proxy, uint opcode, nint* args);
    [LibraryImport(Client)] private static partial int wl_proxy_add_listener(nint proxy, nint implementation, nint data);
    [LibraryImport(Client)] private static partial int wl_display_roundtrip(nint display);
    [LibraryImport(Client)] private static partial void wl_proxy_destroy(nint proxy);
    [LibraryImport(Gdk)] private static partial nint gdk_wayland_display_get_wl_display(nint display);
    [LibraryImport(Gdk)] private static partial nint gdk_wayland_window_get_wl_surface(nint window);
    [LibraryImport(Gdk)] private static partial nint gdk_wayland_device_get_wl_pointer(nint device);
    [LibraryImport("libgobject-2.0.so.0")] internal static partial int g_type_check_instance_is_a(nint instance, nuint type);
    [LibraryImport(WebKit)] internal static partial nuint webkit_pointer_lock_permission_request_get_type();
    [LibraryImport(WebKit)] internal static partial void webkit_permission_request_deny(nint permission);
}
