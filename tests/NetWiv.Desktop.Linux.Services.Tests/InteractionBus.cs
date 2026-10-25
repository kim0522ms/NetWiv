using System.Runtime.InteropServices;
using NetWiv.Desktop.Services;

// Read only the dedicated fixture's actual watcher, item and dbusmenu endpoints.
internal static partial class InteractionBus
{
    internal const string Watcher = "org.kde.StatusNotifierWatcher";
    internal const string WatcherPath = "/StatusNotifierWatcher";
    internal static async Task<T> Call<T>(string destination, string path, string iface, string method, string args, Func<nint, T> read)
    {
        return await Task.Run(() =>
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var bus = new LinuxBus(deadline.Token);
            var reply = bus.Call(destination, path, iface, method, args);
            try { return read(reply); } finally { LinuxNative.g_variant_unref(reply); }
        });
    }
    internal static Task<bool> HasWatcher() => Call("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "NameHasOwner", "('" + Watcher + "',)",
        reply => Child(reply, 0, value => LinuxNative.g_variant_get_boolean(value) != 0));
    internal static Task<string> WatcherOwner() => Call("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "GetNameOwner", "('" + Watcher + "',)", reply => Child(reply, 0, Text));
    internal static Task<uint> ProcessId(string owner) => Call("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "GetConnectionUnixProcessID", "(" + LinuxBus.Quote(owner) + ",)",
        reply => Child(reply, 0, LinuxNative.g_variant_get_uint32));
    internal static Task<T> Property<T>(string destination, string path, string iface, string name, Func<nint, T> read) =>
        Call(destination, path, "org.freedesktop.DBus.Properties", "Get", "(" + LinuxBus.Quote(iface) + ", " + LinuxBus.Quote(name) + ")", reply => Child(reply, 0, wrapper =>
        {
            var value = g_variant_get_variant(wrapper);
            try { return read(value); } finally { LinuxNative.g_variant_unref(value); }
        }));
    internal static Task<string[]> Items() => Property(Watcher, WatcherPath, Watcher, "RegisteredStatusNotifierItems", value =>
        Enumerable.Range(0, checked((int)LinuxNotificationNative.g_variant_n_children(value))).Select(index => Child(value, (nuint)index, Text)).ToArray());
    internal static Task<string> ItemProperty(string item, string property)
    {
        var split = item.IndexOf('/');
        return Property(item[..split], item[split..], "org.kde.StatusNotifierItem", property, Text);
    }
    internal static Task<MenuRow> Layout(string item, string menu) => Call(item[..item.IndexOf('/')], menu, "com.canonical.dbusmenu", "GetLayout", "(0, -1, @as [])", reply => Child(reply, 1, ReadRow));
    private static MenuRow ReadRow(nint row)
    {
        var id = Child(row, 0, g_variant_get_int32);
        var label = Child(row, 1, props => Lookup(props, "label", Text, ""));
        var enabled = Child(row, 1, props => Lookup(props, "enabled", value => LinuxNative.g_variant_get_boolean(value) != 0, true));
        var toggle = Child(row, 1, props => Lookup(props, "toggle-state", g_variant_get_int32, -1));
        var visible = Child(row, 1, props => Lookup(props, "visible", value => LinuxNative.g_variant_get_boolean(value) != 0, true));
        var children = Child(row, 2, array => Enumerable.Range(0, checked((int)LinuxNotificationNative.g_variant_n_children(array)))
            .Select(index => Child(array, (nuint)index, wrapper =>
            {
                var value = g_variant_get_variant(wrapper);
                try { return ReadRow(value); } finally { LinuxNative.g_variant_unref(value); }
            })).ToArray());
        return new(id, label, enabled, toggle, children, visible);
    }
    private static T Lookup<T>(nint dictionary, string key, Func<nint, T> read, T fallback)
    {
        var value = g_variant_lookup_value(dictionary, key, 0);
        if (value == 0) return fallback;
        try { return read(value); } finally { LinuxNative.g_variant_unref(value); }
    }
    private static T Child<T>(nint value, nuint index, Func<nint, T> read)
    {
        var child = LinuxNative.g_variant_get_child_value(value, index);
        try { return read(child); } finally { LinuxNative.g_variant_unref(child); }
    }
    private static string Text(nint value) => LinuxNative.Utf8(LinuxNative.g_variant_get_string(value, out _));
    internal sealed record MenuRow(int Id, string Label, bool Enabled, int Toggle, MenuRow[] Children, bool Visible)
    {
        internal MenuRow Find(string label) => Label == label ? this : Children.SelectMany(child => child.All()).Single(child => child.Label == label);
        private IEnumerable<MenuRow> All() { yield return this; foreach (var child in Children.SelectMany(child => child.All())) yield return child; }
    }
    [LibraryImport("libglib-2.0.so.0")] private static partial nint g_variant_get_variant(nint value);
    [LibraryImport("libglib-2.0.so.0")] private static partial int g_variant_get_int32(nint value);
    [LibraryImport("libglib-2.0.so.0", StringMarshalling = StringMarshalling.Utf8)] private static partial nint g_variant_lookup_value(nint value, string key, nint type);
}
