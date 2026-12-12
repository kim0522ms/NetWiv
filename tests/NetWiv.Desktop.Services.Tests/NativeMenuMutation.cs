using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NetWiv.Desktop;

// A private message to one exact fixture HWND runs assertions inside its native menu loop.
internal sealed unsafe partial class NativeMenuMutation : IDisposable
{
    private const uint Message = 0x86FD;
    private const nuint Identity = 0x4E574D52;
    private readonly nint window;
    private GCHandle root;
    private readonly Action mutation;
    internal Exception? Error { get; private set; }
    internal NativeMenuMutation(nint window, Action mutation)
    {
        this.window = window; this.mutation = mutation;
        root = GCHandle.Alloc(this);
        if (!SetWindowSubclass(window, &Procedure, Identity, (nuint)GCHandle.ToIntPtr(root)))
        { root.Free(); throw new InvalidOperationException("Could not install the owned popup mutation fixture."); }
    }
    internal void Post() => PostMessageW(window, Message, 0, 0);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint Procedure(nint window, uint message, nuint wParam, nint lParam, nuint id, nuint data)
    {
        using var execution = UiExecutionContext.Suppress();
        if (message == Message)
        {
            var owner = (NativeMenuMutation)GCHandle.FromIntPtr((nint)data).Target!;
            try { owner.mutation(); } catch (Exception error) { owner.Error = error; }
            return 0;
        }
        return DefSubclassProc(window, message, wParam, lParam);
    }
    public void Dispose()
    {
        RemoveWindowSubclass(window, &Procedure, Identity);
        root.Free();
    }
    [LibraryImport("comctl32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetWindowSubclass(nint window, delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nuint, nuint, nint> callback, nuint id, nuint data);
    [LibraryImport("comctl32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool RemoveWindowSubclass(nint window, delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nuint, nuint, nint> callback, nuint id);
    [LibraryImport("comctl32")] private static partial nint DefSubclassProc(nint window, uint message, nuint wParam, nint lParam);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool PostMessageW(nint window, uint message, nuint wParam, nint lParam);
}
