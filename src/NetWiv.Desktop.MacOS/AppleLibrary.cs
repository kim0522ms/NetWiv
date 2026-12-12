using System.Reflection;
using System.Runtime.InteropServices;

namespace NetWiv.Desktop;

internal static class AppleLibrary
{
    internal static void Configure(Assembly assembly)
    {
        // In a signed .app the shim is beside the binary, with an alias in Resources.
        var directory = AppContext.BaseDirectory;
        if (!OperatingSystem.IsMacOS() || File.Exists(Path.Combine(directory, "libnetwiv-apple.dylib"))) return;
        var library = Path.Combine(directory, "libdesktop-apple.dylib");
        if (File.Exists(library) && (File.Exists(Path.Combine(directory, "app.deployment.json")) ||
            File.Exists(Path.Combine(directory, "..", "Resources", "app.deployment.json"))))
            NativeLibrary.SetDllImportResolver(assembly, (name, _, _) =>
                name == "netwiv-apple" ? NativeLibrary.Load(library) : 0);
    }
}
