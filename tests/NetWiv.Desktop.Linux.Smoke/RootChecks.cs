using System.Diagnostics;
using NetWiv.Desktop.Linux;

/// <summary>Live windows create and release callback roots at any time, so one comparison of their number proves nothing.
/// Twenty rejected operations that leak a root each exceed every such change and never settle.</summary>
internal static class RootChecks
{
    internal static async Task RejectWithoutLeakAsync(Func<Task> reject, string name)
    {
        var before = LinuxWindow.CallbackRootCount;
        for (var index = 0; index < 20; index++) await reject();
        for (var waited = Stopwatch.StartNew(); LinuxWindow.CallbackRootCount > before;)
        {
            if (waited.Elapsed >= Observation.Limit)
                throw new InvalidOperationException($"{name} retained native callback owners: {before} before, {LinuxWindow.CallbackRootCount} after 20 rejections.");
            await Task.Delay(10);
        }
    }
}
