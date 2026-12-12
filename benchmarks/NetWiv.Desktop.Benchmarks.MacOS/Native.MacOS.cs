using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;

internal static partial class MacBenchmarkNative
{
    private const string Library = "netwiv-benchmark-apple";
    internal static void VerifyApplicationIdentity()
    {
        if (Marshal.PtrToStringUTF8(BundleIdentifier()) != MacBenchmarkProfile.ApplicationId)
            throw new InvalidOperationException("Run the benchmark Mach-O inside its correctly identified application bundle.");
    }
    internal static void VerifyProfile(nint window, Guid identifier)
    {
        if (CheckProfile(window, identifier.ToString("D")) != 1)
            throw new InvalidOperationException("The live WKWebView did not select the exact named persistent benchmark store.");
        if (PrepareForeground() != 1)
            throw new InvalidOperationException("The attested main benchmark window could not prepare its foreground state.");
    }
    internal static async ValueTask VerifyForegroundAsync()
    {
        var completion = StartForegroundCheck();
        if (await completion.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false) != 1)
            throw new InvalidOperationException("The macOS benchmark requires its attested main window to be active, key and unoccluded. No performance measurements were accepted.");
    }
    private static unsafe Task<int> StartForegroundCheck()
    {
        var completion = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var root = GCHandle.Alloc(completion);
        if (CheckForeground(&ForegroundChecked, GCHandle.ToIntPtr(root)) != 1)
        {
            root.Free();
            throw new InvalidOperationException("The native benchmark foreground check was not admitted.");
        }
        // A deadline does not free this root: an admitted native block can still
        // complete. A failed benchmark exits rather than reusing that ownership.
        return completion.Task;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void ForegroundChecked(nint context, int accepted)
    {
        try
        {
            var root = GCHandle.FromIntPtr(context);
            var completion = (TaskCompletionSource<int>)root.Target!;
            root.Free();
            completion.TrySetResult(accepted);
        }
        catch { }
    }
    internal static void CleanupProfile(Guid identifier)
    {
        var result = RemoveProfile(identifier.ToString("D"));
        if (result != 1)
            throw new InvalidOperationException("The owned named WK data store could not be removed within its deadline (status " + result + ").");
    }
    [LibraryImport(Library, EntryPoint = "nw_bench_bundle_identifier")]
    private static partial nint BundleIdentifier();
    [LibraryImport(Library, EntryPoint = "nw_bench_webkit_version")]
    internal static partial nint WebKitVersion();
    [LibraryImport(Library, EntryPoint = "nw_bench_physical_footprint")]
    internal static partial ulong PhysicalFootprint();
    [LibraryImport(Library, EntryPoint = "nw_bench_verify_profile", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int CheckProfile(nint window, string identifier);
    [LibraryImport(Library, EntryPoint = "nw_bench_prepare_foreground")]
    private static partial int PrepareForeground();
    [LibraryImport(Library, EntryPoint = "nw_bench_check_foreground")]
    private static unsafe partial int CheckForeground(delegate* unmanaged[Cdecl]<nint, int, void> completion, nint context);
    [LibraryImport(Library, EntryPoint = "nw_bench_remove_profile", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int RemoveProfile(string identifier);
}

internal static class BenchmarkEngine
{
    internal static string Version => Marshal.PtrToStringUTF8(MacBenchmarkNative.WebKitVersion())
        ?? throw new InvalidOperationException("The loaded WebKit framework version is unavailable.");
}

internal static class BenchmarkMemory
{
    internal const string MetricSuffix = "physical_footprint_bytes";
    internal static long ReadBytes()
    {
        var value = MacBenchmarkNative.PhysicalFootprint();
        return value > 0 ? checked((long)value) : throw new InvalidOperationException("The parent physical footprint counter is unavailable.");
    }
}
