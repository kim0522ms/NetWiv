using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// Installed only on an idle connection. Interrupt the real statement from its VM steps,
// never from a race between a timer and query completion.
internal sealed unsafe partial class SqliteProgress : IDisposable
{
    private readonly nint database;
    private GCHandle cancellation;

    internal SqliteProgress(nint database, CancellationTokenSource source)
    {
        this.database = database;
        cancellation = GCHandle.Alloc(source);
        try { Set(100, &Cancel, GCHandle.ToIntPtr(cancellation)); }
        catch { cancellation.Free(); throw; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Cancel(nint state)
    {
        ((CancellationTokenSource)GCHandle.FromIntPtr(state).Target!).Cancel();
        return 0; // Only the product's cancellation registration should interrupt SQLite.
    }

    private void Set(int steps, delegate* unmanaged[Cdecl]<nint, int> callback, nint state)
    {
        if (OperatingSystem.IsWindows()) Windows(database, steps, callback, state);
        else Unix(database, steps, callback, state);
    }

    public void Dispose()
    {
        Set(0, null, 0);
        cancellation.Free();
    }

    [LibraryImport("winsqlite3", EntryPoint = "sqlite3_progress_handler")]
    private static partial void Windows(nint db, int steps, delegate* unmanaged[Cdecl]<nint, int> callback, nint state);
    [LibraryImport("sqlite3", EntryPoint = "sqlite3_progress_handler")]
    private static partial void Unix(nint db, int steps, delegate* unmanaged[Cdecl]<nint, int> callback, nint state);
}
