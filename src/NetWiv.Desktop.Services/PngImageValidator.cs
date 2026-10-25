using System.Buffers.Binary;
using System.IO.Compression;

namespace NetWiv.Desktop.Services;

// AppKit and WIC accept incomplete PNG scanlines and fill missing pixels with zero.
// Validate the compressed row extent; the native decoder still owns sample decoding.
internal static class PngImageValidator
{
    internal static unsafe void Validate(ReadOnlySpan<byte> encoded)
    {
        if (encoded.Length < 33 || !encoded.Slice(8, 8).SequenceEqual(new byte[] { 0, 0, 0, 13, 73, 72, 68, 82 }))
            throw new InvalidDataException("The PNG header is incomplete.");
        var width = BinaryPrimitives.ReadUInt32BigEndian(encoded[16..]);
        var height = BinaryPrimitives.ReadUInt32BigEndian(encoded[20..]);
        int depth = encoded[24], color = encoded[25], interlace = encoded[28];
        int channels = color switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => 0 };
        if (width == 0 || height == 0 || (ulong)width * height > 64UL * 1024 * 1024 ||
            channels == 0 || !(depth is 8 or 16 || color is 0 or 3 && depth is 1 or 2 or 4) ||
            color == 3 && depth == 16 || encoded[26] != 0 || encoded[27] != 0 || interlace > 1)
            throw new InvalidDataException("The PNG dimensions or sample format are invalid.");
        var ended = false; var hasData = false;
        for (var offset = 8; offset <= encoded.Length - 12;)
        {
            var size = BinaryPrimitives.ReadUInt32BigEndian(encoded[offset..]);
            if (size > (uint)(encoded.Length - offset - 12)) throw new InvalidDataException("The PNG chunk is truncated.");
            var type = encoded.Slice(offset + 4, 4);
            if (type.SequenceEqual("IDAT"u8) && size != 0) hasData = true;
            offset += (int)size + 12;
            if (type.SequenceEqual("IEND"u8))
            {
                if (size != 0 || offset != encoded.Length) throw new InvalidDataException("The PNG end chunk is invalid.");
                ended = true;
                break;
            }
        }
        if (!ended || !hasData) throw new InvalidDataException("The PNG image data is incomplete.");
        // ZLibStream reads synchronously. Keep its borrowed input pinned until both
        // streams are disposed; no compressed-data array or pooled retention is needed.
        fixed (byte* input = encoded)
        {
            using var compressed = new IdatStream(input, encoded.Length);
            using var rows = new ZLibStream(compressed, CompressionMode.Decompress);
            if (interlace == 0) ReadPass(width, height);
            else
            {
                ReadOnlySpan<int> x = [0, 4, 0, 2, 0, 1, 0], y = [0, 0, 4, 0, 2, 0, 1];
                ReadOnlySpan<int> dx = [8, 8, 4, 4, 2, 2, 1], dy = [8, 8, 8, 4, 4, 2, 2];
                for (var pass = 0; pass < 7; pass++)
                    ReadPass(Extent(width, x[pass], dx[pass]), Extent(height, y[pass], dy[pass]));
            }
            if (rows.ReadByte() != -1) throw new InvalidDataException("The PNG contains excess scanline data.");

            void ReadPass(uint columns, uint count)
            {
                if (columns == 0 || count == 0) return;
                Span<byte> buffer = stackalloc byte[1024];
                var rowBytes = checked((int)(((ulong)columns * (uint)(channels * depth) + 7) / 8));
                for (uint row = 0; row < count; row++)
                {
                    var filter = rows.ReadByte();
                    if (filter < 0 || filter > 4) throw new InvalidDataException("The PNG scanline filter is invalid.");
                    var remaining = rowBytes;
                    while (remaining != 0)
                    {
                        var read = rows.Read(buffer[..Math.Min(buffer.Length, remaining)]);
                        if (read == 0) throw new InvalidDataException("The PNG scanlines are incomplete.");
                        remaining -= read;
                    }
                }
            }
        }
    }

    private sealed unsafe class IdatStream(byte* input, int length) : Stream
    {
        private int nextChunk = 8, position, remaining;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            var source = new ReadOnlySpan<byte>(input, length);
            var written = 0;
            while (written < buffer.Length)
            {
                while (remaining == 0)
                {
                    if (nextChunk > source.Length - 12) return written;
                    var size = BinaryPrimitives.ReadUInt32BigEndian(source[nextChunk..]);
                    if (size > (uint)(source.Length - nextChunk - 12)) throw new InvalidDataException("The PNG chunk is truncated.");
                    var isData = source.Slice(nextChunk + 4, 4).SequenceEqual("IDAT"u8);
                    position = nextChunk + 8;
                    nextChunk += (int)size + 12;
                    if (isData) remaining = (int)size;
                }
                var take = Math.Min(remaining, buffer.Length - written);
                source.Slice(position, take).CopyTo(buffer[written..]);
                position += take; remaining -= take; written += take;
            }
            return written;
        }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static uint Extent(uint size, int start, int step) => size <= start ? 0 : (size - (uint)start + (uint)step - 1) / (uint)step;
}
