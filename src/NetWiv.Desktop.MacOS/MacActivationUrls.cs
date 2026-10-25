using System.Runtime.InteropServices;

namespace NetWiv.Desktop.MacOS;

internal static class MacActivationUrls
{
    internal const int MaximumUrls = 128;
    internal const int MaximumUtf8Bytes = 1024 * 1024;

    internal static unsafe Uri[] Copy(nuint count, nint urls)
    {
        if (count > MaximumUrls || count != 0 && urls == 0)
            throw new InvalidDataException("Invalid AppKit activation URL batch.");
        var remaining = MaximumUtf8Bytes;
        // Validate the complete borrowed batch before allocating URI/string copies.
        for (var index = 0; index < (int)count; index++)
        {
            var value = (byte*)Marshal.ReadIntPtr(urls, index * IntPtr.Size);
            if (value == null) throw new InvalidDataException("An AppKit activation URL is missing.");
            var length = 0;
            while (value[length] != 0)
            {
                if (length == remaining) throw new InvalidDataException("The AppKit activation URL batch exceeds its byte limit.");
                length++;
            }
            remaining -= length;
        }
        var copied = new Uri[(int)count];
        for (var index = 0; index < copied.Length; index++)
            copied[index] = new Uri(Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(urls, index * IntPtr.Size))!, UriKind.Absolute);
        return copied;
    }
}
