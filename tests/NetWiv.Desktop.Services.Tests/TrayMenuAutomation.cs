using System.Runtime.InteropServices;

/// <summary>Sends menu keys only while this fixture's broker owns the thread's native popup menu.</summary>
internal sealed unsafe partial class TrayMenuAutomation : IDisposable
{
    private readonly Timer timer;
    private int observed, forced;
    internal bool ForcedCancellation => Volatile.Read(ref forced) != 0;
    internal TrayMenuAutomation(nint owner, bool select, Action? onObserved = null)
    {
        var thread = GetCurrentThreadId();
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        timer = new Timer(_ =>
        {
            var info = new GuiThreadInfo { Size = (uint)sizeof(GuiThreadInfo) };
            if (GetGUIThreadInfo(thread, ref info) && info.MenuOwner == owner && (info.Flags & 0x10) != 0)
            {
                var first = Interlocked.Exchange(ref observed, 1) == 0;
                if (first && onObserved is not null) onObserved();
                if (first && select)
                {
                    PostMessageW(owner, 0x100, 0x28, 0); // Down selects the first enabled fixture item.
                    PostMessageW(owner, 0x100, 0x0D, 0); // Enter chooses it in the native menu loop.
                }
                else if (first && onObserved is null) PostMessageW(owner, 0x1F, 0, 0); // Cancel only this broker's native menu.
            }
            if (deadline.Elapsed >= TimeSpan.FromSeconds(20) && Interlocked.Exchange(ref forced, 1) == 0)
                PostMessageW(owner, 0x1F, 0, 0);
        }, null, 100, 100);
    }
    internal bool Observed => Volatile.Read(ref observed) != 0;
    public void Dispose() => timer.DisposeAsync().AsTask().GetAwaiter().GetResult();
    [StructLayout(LayoutKind.Sequential)] private struct GuiThreadInfo
    {
        public uint Size; public uint Flags; public nint Active; public nint Focus; public nint Capture;
        public nint MenuOwner; public nint MoveSize; public nint Caret;
        public int Left; public int Top; public int Right; public int Bottom;
    }
    [LibraryImport("kernel32")] private static partial uint GetCurrentThreadId();
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool PostMessageW(nint window, uint message, nuint wParam, nint lParam);
}
