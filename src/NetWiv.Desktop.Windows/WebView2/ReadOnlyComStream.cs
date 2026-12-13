// Adapted from the NetWiv-owned archival Windows projection; see src/NetWiv.Platform.Windows.
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace NetWiv.Desktop.Windows.WebView2;

[GeneratedComInterface, Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90")]
internal partial interface IAgileObject { }

[GeneratedComClass]
internal sealed partial class ReadOnlyComStream : IComStream, IAgileObject
{
    private const int STG_E_ACCESSDENIED = unchecked((int)0x80030005);
    private const int STG_E_INVALIDFUNCTION = unchecked((int)0x80030001);
    private const int E_INVALIDARG = unchecked((int)0x80070057);
    private const int S_OK = 0;
    private const int S_FALSE = 1;

    private readonly ReadOnlyMemory<byte> _contents;
    private readonly long _length;
    private readonly ResourceReader? _reader;
    private long _position;

    internal ReadOnlyComStream(ReadOnlyMemory<byte> contents)
    {
        _contents = contents;
        _length = contents.Length;
    }

    internal ReadOnlyComStream(Stream source, long length, CancellationToken token)
    {
        _length = length;
        _reader = new ResourceReader(source, token);
    }

    public int Read(nint buffer, uint count, nint bytesRead)
    {
        lock (this) return ReadCore(buffer, count, bytesRead);
    }

    private unsafe int ReadCore(nint buffer, uint count, nint bytesRead)
    {
        if (buffer == 0 && count != 0)
        {
            return E_INVALIDARG;
        }

        if (_reader is not null)
        {
            if (bytesRead != 0) *(uint*)bytesRead = 0;
            try
            {
                int requested = checked((int)Math.Min(count, Math.Max(0, _length - _position)));
                if (requested != 0)
                {
                    _reader.Read(_position, new Span<byte>((void*)buffer, requested));
                    _position += requested;
                    if (_position == _length) _reader.Dispose();
                }
                if (bytesRead != 0) *(uint*)bytesRead = (uint)requested;
                return requested == count ? S_OK : S_FALSE;
            }
            catch
            {
                _reader.Dispose();
                return unchecked((int)0x8003001E); // STG_E_READFAULT
            }
        }
        int available = (int)Math.Min(count, (ulong)Math.Max(0, _contents.Length - _position));
        if (available != 0)
        {
            _contents.Span.Slice((int)_position, available).CopyTo(new Span<byte>((void*)buffer, available));
            _position += available;
        }

        if (bytesRead != 0)
        {
            *(uint*)bytesRead = (uint)available;
        }

        return available == count ? S_OK : S_FALSE;
    }

    public int Write(nint buffer, uint count, nint bytesWritten) => STG_E_ACCESSDENIED;

    public int Seek(long move, uint origin, nint newPosition)
    {
        lock (this) return SeekCore(move, origin, newPosition);
    }

    private unsafe int SeekCore(long move, uint origin, nint newPosition)
    {
        long originPosition = origin switch
        {
            0 => 0,
            1 => _position,
            2 => _length,
            _ => -1,
        };
        if (originPosition < 0)
        {
            return E_INVALIDARG;
        }

        long position;
        try
        {
            position = checked(originPosition + move);
        }
        catch (OverflowException)
        {
            return E_INVALIDARG;
        }

        if (position < 0)
        {
            return E_INVALIDARG;
        }

        _position = position;
        if (newPosition != 0)
        {
            *(ulong*)newPosition = (ulong)position;
        }

        return S_OK;
    }

    public int SetSize(ulong newSize) => STG_E_ACCESSDENIED;

    // CopyTo is unsupported; retain the borrowed native destination as a raw pointer.
    // Wrapping an unused STA stream would defer its Release to a GC finalizer thread.
    public int CopyTo(nint stream, ulong count, nint bytesRead, nint bytesWritten) => STG_E_INVALIDFUNCTION;

    public int Commit(uint flags) => S_OK;

    public int Revert() => STG_E_INVALIDFUNCTION;

    public int LockRegion(ulong offset, ulong count, uint type) => STG_E_INVALIDFUNCTION;

    public int UnlockRegion(ulong offset, ulong count, uint type) => STG_E_INVALIDFUNCTION;

    public unsafe int Stat(nint stat, uint flags)
    {
        if (stat == 0)
        {
            return E_INVALIDARG;
        }

        // STATSTG: leave all fields zero except cbSize, whose offset is 16 on x64 and 8 on x86.
        int size = IntPtr.Size == 8 ? 80 : 72;
        new Span<byte>((void*)stat, size).Clear();
        *(ulong*)((byte*)stat + (IntPtr.Size == 8 ? 16 : 8)) = (ulong)_length;
        return S_OK;
    }

    public int Clone(out IComStream? stream)
    {
        if (_reader is not null) { stream = null; return STG_E_INVALIDFUNCTION; }
        lock (this) stream = new ReadOnlyComStream(_contents) { _position = _position };
        return S_OK;
    }

    internal void Abort() => _reader?.Dispose();

    // WebView2 pulls on a background thread only when the COM stream is agile. A weak cancellation callback allows
    // a discarded COM stream to release its source even if the page stays alive.
    private sealed class ResourceReader : IDisposable
    {
        private readonly CancellationToken token;
        private readonly CancellationTokenRegistration registration;
        private Stream? source;
        private long offset;

        internal ResourceReader(Stream body, CancellationToken cancellation)
        {
            source = body;
            token = cancellation;
            registration = token.UnsafeRegister(static state =>
            {
                if (((WeakReference<ResourceReader>)state!).TryGetTarget(out var owner)) owner.Dispose();
            }, new WeakReference<ResourceReader>(this));
        }

        internal void Read(long position, Span<byte> target)
        {
            lock (this) ReadCore(position, target);
        }

        private void ReadCore(long position, Span<byte> target)
        {
            var input = source ?? throw new ObjectDisposedException(nameof(ResourceReader));
            if (offset != position) throw new IOException("The resource is a forward-only stream.");
            byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(Math.Min(64 * 1024, target.Length));
            try
            {
                while (!target.IsEmpty)
                {
                    token.ThrowIfCancellationRequested();
                    var pending = input.ReadAsync(buffer.AsMemory(0, Math.Min(target.Length, 64 * 1024)), token);
                    int count = pending.IsCompletedSuccessfully ? pending.Result : pending.AsTask().GetAwaiter().GetResult();
                    if (count == 0) throw new EndOfStreamException();
                    token.ThrowIfCancellationRequested();
                    buffer.AsSpan(0, count).CopyTo(target);
                    target = target[count..];
                    offset += count;
                }
            }
            finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
        }

        public void Dispose()
        {
            registration.Unregister();
            try { lock (this) Interlocked.Exchange(ref source, null)?.Dispose(); }
            catch (Exception) { /* Disposal cannot cross the COM or finalizer boundary. */ }
            GC.SuppressFinalize(this);
        }

        ~ResourceReader() => Dispose();
    }
}
