using System.Runtime.InteropServices;

internal static partial class BenchmarkEngine
{
    internal static string Version
    {
        get
        {
            Marshal.ThrowExceptionForHR(GetAvailableBrowserVersion(null, out var version));
            try { return "WebView2 " + Marshal.PtrToStringUni(version); }
            finally { Marshal.FreeCoTaskMem(version); }
        }
    }

    [LibraryImport("WebView2Loader.dll", EntryPoint = "GetAvailableCoreWebView2BrowserVersionString", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int GetAvailableBrowserVersion(string? browserExecutableFolder, out nint version);
}
