using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using NetWiv.Desktop.Windows.Interop;
using NetWiv.Desktop.Windows.WebView2;

namespace NetWiv.Desktop.Windows;

internal sealed partial class WindowsWindow
{
    private OleDropTarget? _dropTarget;
    private bool _dropRegistered;
    private ExternalDropMode _externalDrop;
    private long _dropGeneration;
    private FileGesture? _fileGesture;
    internal bool BrowserDragAccepted => Volatile.Read(ref _fileGesture)?.BrowserAccepted == true;

    // Read the attachment synchronously while WebView2 still owns the event arguments.
    private static unsafe string? ReadBrowserFilePath(ICoreWebView2WebMessageReceivedEventArgs args)
    {
        if (args is not ICoreWebView2WebMessageReceivedEventArgs2 extended) return null;
        ICoreWebView2ObjectCollectionView? objects = null;
        ICoreWebView2File? file = null;
        nint item = 0, path = 0, pointer = 0;
        try
        {
            if (extended.GetAdditionalObjects(out objects) < 0 || objects is null ||
                objects.GetCount(out var count) < 0 || count != 1 ||
                objects.GetValueAtIndex(0, out item) < 0 || item == 0) return null;
            Guid iid = new("F2C19559-6BC1-4583-A757-90021BE9AFEC");
            if (Marshal.QueryInterface(item, in iid, out pointer) < 0) return null;
            file = UniqueComInterfaceMarshaller<ICoreWebView2File>.ConvertToManaged((void*)pointer);
            if (file is null || file.GetPath(out path) < 0 || path == 0) return null;
            var value = Marshal.PtrToStringUni(path);
            return !string.IsNullOrWhiteSpace(value) && Path.IsPathFullyQualified(value) ? value : null;
        }
        finally
        {
            Marshal.FreeCoTaskMem(path);
            ComOwnership.Release(file);
            if (pointer != 0) Marshal.Release(pointer);
            if (item != 0) Marshal.Release(item);
            ComOwnership.Release(objects);
        }
    }

    private sealed class FileGesture(ExternalDropMode mode, long generation, long sequence)
    {
        internal readonly ExternalDropMode Mode = mode;
        internal readonly long Generation = generation, Sequence = sequence;
        internal string[]? Paths;
        internal Point Position;
        internal LogicalPoint WindowPosition;
        internal bool Revoked, BrowserEntered, Forwarding;
        internal volatile bool BrowserAccepted;
    }

    private unsafe void RegisterFileDrop()
    {
        _dropTarget = new OleDropTarget(this);
        void* target = ComInterfaceMarshaller<IOleDropTarget>.ConvertToUnmanaged(_dropTarget);
        try { NativeMethods.Check(NativeMethods.RegisterDragDrop(Handle, (nint)target)); _dropRegistered = true; }
        finally { ComInterfaceMarshaller<IOleDropTarget>.Free(target); }
    }

    private void RevokeFileDrag()
    {
        _dropGeneration++;
        if (_fileGesture is not { } drag) return;
        drag.Revoked = true; drag.Paths = null; drag.BrowserAccepted = false;
        if (drag.BrowserEntered && !drag.Forwarding)
        {
            drag.BrowserEntered = false;
            if (_composition is { } composition) NativeMethods.Check(composition.DragLeave());
        }
        // Retain a tombstone until native Leave/Drop. Changing modes never admits
        // the tail of an already-revoked gesture into a replacement document.
    }

    private bool LiveGesture(FileGesture drag) => !_closed && !_backend.IsStopping && !drag.Revoked
        && drag.Generation == _dropGeneration && drag.Sequence == _sequence && _composition is not null;

    private void SetDropPoint(FileGesture drag, Point screen)
    {
        // OLE can enter under a virtualized DPI context. POINTL is in physical screen pixels.
        var previous = NativeMethods.SetThreadDpiAwarenessContext(-4);
        try
        {
            var client = screen;
            var window = _parent ?? this;
            NativeMethods.Check(NativeMethods.ScreenToClient(window.Handle, ref client));
            drag.WindowPosition = DpiCoordinates.ToLogical(new PhysicalPoint(client.X, client.Y), window.Dpi / 96d);
            NativeMethods.Check(NativeMethods.ScreenToClient(Handle, ref screen));
            drag.Position = screen;
        }
        finally { if (previous != 0) NativeMethods.SetThreadDpiAwarenessContext(previous); }
    }

    private void PublishFileDrag(FileGesture drag, FileDragKind kind)
    {
        if (!LiveGesture(drag) || drag.Paths is not { } paths) return;
        _callbacks.FileDrag?.Invoke(new FileDragEvent(kind,
            DpiCoordinates.ToLogical(new PhysicalPoint(drag.Position.X, drag.Position.Y), Dpi / 96d), paths)
            { WindowPosition = drag.WindowPosition });
    }

    private void DropEnter(nint data, uint keys, Point screen, ref uint effect)
    {
        RevokeFileDrag();
        var drag = new FileGesture(_externalDrop, _dropGeneration, _sequence);
        _fileGesture = drag;
        SetDropPoint(drag, screen);
        uint offered = effect; effect = 0;
        if (!LiveGesture(drag) || drag.Mode == ExternalDropMode.Disabled) return;
        if (drag.Mode == ExternalDropMode.Browser)
        {
            effect = offered;
            drag.BrowserEntered = true;
            drag.Forwarding = true;
            try { NativeMethods.Check(_composition!.DragEnter(data, keys, drag.Position, ref effect)); }
            finally { drag.Forwarding = false; }
            effect &= offered;
            if (!LiveGesture(drag)) { RevokeFileDrag(); effect = 0; }
            return;
        }
        if ((offered & 1) == 0) return;
        string[]? paths = CopyDropPaths(data);
        // IDataObject belongs to another component and may pump/reenter while GetData runs.
        if (!LiveGesture(drag) || paths is not { Length: > 0 }) return;
        drag.Paths = paths;
        effect = 1;
        PublishFileDrag(drag, FileDragKind.Entered);
    }

    private void DropOver(uint keys, Point screen, ref uint effect)
    {
        uint offered = effect; effect = 0;
        if (_fileGesture is not { } drag || !LiveGesture(drag)) return;
        SetDropPoint(drag, screen);
        if (drag.Mode == ExternalDropMode.Browser && drag.BrowserEntered)
        {
            effect = offered; drag.Forwarding = true;
            try { NativeMethods.Check(_composition!.DragOver(keys, drag.Position, ref effect)); }
            finally { drag.Forwarding = false; }
            effect &= offered;
            if (!LiveGesture(drag)) { RevokeFileDrag(); effect = 0; }
            drag.BrowserAccepted = effect != 0;
        }
        else if (drag.Mode == ExternalDropMode.NativeFiles && drag.Paths is not null && (offered & 1) != 0)
        { effect = 1; PublishFileDrag(drag, FileDragKind.Over); }
    }

    private void DropLeave()
    {
        FileGesture? drag = _fileGesture;
        _fileGesture = null;
        if (drag is null) return;
        if (drag.BrowserEntered) { drag.BrowserEntered = false; NativeMethods.Check(_composition!.DragLeave()); }
        else PublishFileDrag(drag, FileDragKind.Left);
    }

    private void DropFiles(nint data, uint keys, Point screen, ref uint effect)
    {
        uint offered = effect; effect = 0;
        FileGesture? drag = _fileGesture;
        try
        {
            if (drag is null || !LiveGesture(drag)) return;
            SetDropPoint(drag, screen);
            if (drag.Mode == ExternalDropMode.Browser && drag.BrowserEntered)
            {
                drag.BrowserEntered = false; effect = offered;
                NativeMethods.Check(_composition!.Drop(data, keys, drag.Position, ref effect));
                effect &= offered;
                if (!LiveGesture(drag)) effect = 0;
            }
            else if (drag.Mode == ExternalDropMode.NativeFiles && drag.Paths is not null && (offered & 1) != 0)
            {
                string[]? paths = CopyDropPaths(data);
                if (!LiveGesture(drag) || paths is not { Length: > 0 }) return;
                drag.Paths = paths; effect = 1;
                PublishFileDrag(drag, FileDragKind.Dropped);
            }
        }
        finally { if (ReferenceEquals(_fileGesture, drag)) _fileGesture = null; }
    }

    private static unsafe string[]? CopyDropPaths(nint data)
    {
        if (data == 0) return null;
        var format = new FormatEtc { Format = 15, Aspect = 1, Index = -1, Medium = 1 };
        StorageMedium medium = default;
        int result = ((delegate* unmanaged[Stdcall]<nint, FormatEtc*, StorageMedium*, int>)CompositionAbi.Slot(data, 3))(data, &format, &medium);
        if (result < 0) return null;
        try
        {
            if (medium.Type != 1 || medium.Global == 0) return null;
            ulong bytes = (ulong)DropMemory.GlobalSize(medium.Global);
            if (bytes is < 22 or > 2 * 1024 * 1024 + 20) return null;
            nint memory = DropMemory.GlobalLock(medium.Global);
            if (memory == 0) return null;
            try
            {
                uint offset = *(uint*)memory;
                if (offset < 20 || offset >= bytes) return null;
                if (*((int*)memory + 4) == 0)
                {
                    ReadOnlySpan<byte> ansiNames = new((void*)(memory + (int)offset), checked((int)(bytes - offset)));
                    int count = 0;
                    while (!ansiNames.IsEmpty && ansiNames[0] != 0)
                    {
                        int end = ansiNames.IndexOf((byte)0);
                        if (end <= 0 || ++count > 1024) return null;
                        ansiNames = ansiNames[(end + 1)..];
                    }
                    if (ansiNames.IsEmpty) return null;
                    var ansiPaths = new string[count];
                    int ansiTotal = 0;
                    for (int index = 0; index < count; index++)
                    {
                        uint length = NativeMethods.DragQueryFile(medium.Global, (uint)index, null, 0);
                        if (length == 0 || length > 1024 * 1024 || (ansiTotal += (int)length) > 1024 * 1024) return null;
                        char[] path = new char[length + 1];
                        fixed (char* buffer = path)
                            if (NativeMethods.DragQueryFile(medium.Global, (uint)index, buffer, (uint)path.Length) != length) return null;
                        ansiPaths[index] = new string(path, 0, (int)length);
                        if (!Path.IsPathFullyQualified(ansiPaths[index])) return null;
                    }
                    return ansiPaths;
                }
                // Validate Unicode DROPFILES directly within the bounded allocation.
                if ((offset & 1) != 0) return null;
                ReadOnlySpan<char> names = new((void*)(memory + (int)offset), checked((int)(bytes - offset) / 2));
                var paths = new List<string>();
                int total = 0;
                while (!names.IsEmpty && names[0] != '\0')
                {
                    int end = names.IndexOf('\0');
                    if (end <= 0 || paths.Count >= 1024 || (total += end) > 1024 * 1024) return null;
                    string path = new(names[..end]);
                    if (!Path.IsPathFullyQualified(path)) return null;
                    paths.Add(path); names = names[(end + 1)..];
                }
                return !names.IsEmpty ? paths.ToArray() : null;
            }
            finally { DropMemory.GlobalUnlock(medium.Global); }
        }
        finally { NativeMethods.ReleaseStgMedium(ref medium); }
    }

    internal int InputCallback(Action callback)
    {
        using var execution = UiExecutionContext.Suppress();
        if (!_backend.Dispatcher.CheckAccess()) return unchecked((int)0x8001010e);
        _nativeInputDepth++;
        try { callback(); return 0; }
        catch (Exception error) { _backend.Fail(error); return unchecked((int)0x80004005); }
        finally { ExitNativeInput(); }
    }

    [GeneratedComClass]
    private sealed partial class OleDropTarget(WindowsWindow host) : IOleDropTarget
    {
        public int DragEnter(nint data, uint keys, Point point, ref uint effect)
        { uint value = effect; int result = host.InputCallback(() => host.DropEnter(data, keys, point, ref value)); effect = result < 0 ? 0 : value; return result; }
        public int DragOver(uint keys, Point point, ref uint effect)
        { uint value = effect; int result = host.InputCallback(() => host.DropOver(keys, point, ref value)); effect = result < 0 ? 0 : value; return result; }
        public int DragLeave() => host.InputCallback(host.DropLeave);
        public int Drop(nint data, uint keys, Point point, ref uint effect)
        { uint value = effect; int result = host.InputCallback(() => host.DropFiles(data, keys, point, ref value)); effect = result < 0 ? 0 : value; return result; }
    }
}

[GeneratedComInterface, Guid("00000122-0000-0000-C000-000000000046")]
internal partial interface IOleDropTarget
{
    [PreserveSig] int DragEnter(nint data, uint keys, Point point, ref uint effect);
    [PreserveSig] int DragOver(uint keys, Point point, ref uint effect);
    [PreserveSig] int DragLeave();
    [PreserveSig] int Drop(nint data, uint keys, Point point, ref uint effect);
}
internal static partial class DropMemory
{
    [LibraryImport("kernel32.dll")] internal static partial nuint GlobalSize(nint memory);
    [LibraryImport("kernel32.dll")] internal static partial nint GlobalLock(nint memory);
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static partial bool GlobalUnlock(nint memory);
}
