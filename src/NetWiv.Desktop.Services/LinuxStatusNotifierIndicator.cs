using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NetWiv.Desktop.Services;

// Own subclass of the public Ayatana 0.5.90 AppIndicator ABI. Suppresses only
// legacy GtkStatusIcon/XEmbed fallback; watcher registration remains Ayatana's.
// Public tail layout: app-indicator.h at tag 0.5.90. GObjectClass is queried,
// never projected or modified. The optional native test checks header offsetof.
internal static unsafe partial class LinuxStatusNotifierIndicator
{
    private static readonly object Gate = new();
    private static nuint type;
    private static uint fallbackOffset;

    internal static bool HasCompatibleAbi
    {
        get
        {
            g_type_query(app_indicator_get_type(), out var indicator);
            g_type_query(g_object_get_type(), out var objectType);
            return Compatible(indicator, objectType);
        }
    }

    internal static nint Create(string id, string icon)
    {
        var derived = GetTypeId();
        var values = stackalloc Value[3];
        values[0] = values[1] = values[2] = default;
        try
        {
            for (var index = 0; index < 3; index++) g_value_init(ref values[index], 16 << 2); // G_TYPE_STRING.
            g_value_set_string(ref values[0], id);
            g_value_set_string(ref values[1], "ApplicationStatus");
            g_value_set_string(ref values[2], icon);
            fixed (byte* idName = "id\0"u8, categoryName = "category\0"u8, iconName = "icon-name\0"u8)
            {
                var names = stackalloc nint[3] { (nint)idName, (nint)categoryName, (nint)iconName };
                var instance = g_object_new_with_properties(derived, 3, names, values);
                return instance != 0 ? instance : throw new InvalidOperationException("StatusNotifier indicator creation failed.");
            }
        }
        finally { for (var index = 0; index < 3; index++) if (values[index].Type != 0) g_value_unset(ref values[index]); }
    }

    private static nuint GetTypeId()
    {
        lock (Gate)
        {
            if (type != 0) return type;
            var parent = app_indicator_get_type();
            g_type_query(parent, out var indicator);
            g_type_query(g_object_get_type(), out var objectType);
            // 0.5.90 has 8 signal/reserved slots, fallback/unfallback, then 6
            // reserved slots. Newer unknown layouts must fail before any write.
            if (indicator.Type != parent || !Compatible(indicator, objectType))
                throw new PlatformNotSupportedException("This StatusNotifier adapter requires the Ayatana AppIndicator 0.5.90 public class ABI.");
            fallbackOffset = checked(objectType.ClassSize + 8 * (uint)sizeof(nint));
            var parentClass = g_type_class_ref(parent);
            var original = *(nint*)((byte*)parentClass + fallbackOffset);
            try
            {
                var registered = g_type_register_static_simple(parent, "NetWivStatusNotifierIndicator", indicator.ClassSize,
                    (nint)(delegate* unmanaged[Cdecl]<nint, nint, void>)&InitializeClass, indicator.InstanceSize, 0, 0);
                if (registered == 0) throw new InvalidOperationException("StatusNotifier indicator class registration failed.");
                var ownClass = g_type_class_ref(registered);
                try
                {
                    if (original == 0 || *(nint*)((byte*)parentClass + fallbackOffset) != original ||
                        *(nint*)((byte*)ownClass + fallbackOffset) != 0)
                        throw new InvalidOperationException("StatusNotifier subclass ownership validation failed.");
                }
                finally { g_type_class_unref(ownClass); }
                return type = registered;
            }
            finally { g_type_class_unref(parentClass); }
        }
    }

    private static bool Compatible(TypeQuery indicator, TypeQuery objectType) => sizeof(nint) == 8 && indicator.Type != 0 && objectType.Type != 0 &&
        indicator.ClassSize == objectType.ClassSize + 16 * sizeof(nint) && indicator.InstanceSize == objectType.InstanceSize;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void InitializeClass(nint ownClass, nint data) => *(nint*)((byte*)ownClass + fallbackOffset) = 0;

    [StructLayout(LayoutKind.Sequential)] private struct TypeQuery { internal nuint Type; internal nint Name; internal uint ClassSize, InstanceSize; }
    [StructLayout(LayoutKind.Sequential)] private struct Value { internal nuint Type; internal ulong First, Second; }
    [LibraryImport("libayatana-appindicator3.so.1")] private static partial nuint app_indicator_get_type();
    [LibraryImport("libgobject-2.0.so.0")] private static partial nuint g_object_get_type();
    [LibraryImport("libgobject-2.0.so.0")] private static partial void g_type_query(nuint type, out TypeQuery query);
    [LibraryImport("libgobject-2.0.so.0")] private static partial nint g_type_class_ref(nuint type);
    [LibraryImport("libgobject-2.0.so.0")] private static partial void g_type_class_unref(nint klass);
    [LibraryImport("libgobject-2.0.so.0", StringMarshalling = StringMarshalling.Utf8)] private static partial nuint g_type_register_static_simple(nuint parent, string name, uint classSize, nint initializeClass, uint instanceSize, nint initializeInstance, uint flags);
    [LibraryImport("libgobject-2.0.so.0")] private static partial nint g_value_init(ref Value value, nuint type);
    [LibraryImport("libgobject-2.0.so.0", StringMarshalling = StringMarshalling.Utf8)] private static partial void g_value_set_string(ref Value value, string text);
    [LibraryImport("libgobject-2.0.so.0")] private static partial void g_value_unset(ref Value value);
    [LibraryImport("libgobject-2.0.so.0")] private static partial nint g_object_new_with_properties(nuint type, uint count, nint* names, Value* values);
}
