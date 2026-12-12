using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace NetWiv.Desktop.Integration;

// ShellLink and property-store ABI prefixes follow shobjidl_core.h/propsys.h.
// Rendering uses an in-memory stream: only AppRegistration.Apply writes the artifact.
internal static unsafe partial class WindowsNotificationShortcut
{
    private static readonly Guid ClassId = new("00021401-0000-0000-C000-000000000046");
    private static readonly Guid LinkId = new("000214F9-0000-0000-C000-000000000046");
    private static readonly ShortcutPropertyKey AppIdKey = new() { Format = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), Id = 5 };

    internal static RegistrationArtifact Create(DesktopAppIdentity identity, string? programsDirectory)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Creating a notification shortcut requires Windows Shell COM.");
        if (identity.Identifier.Length > 128) throw new ArgumentException("A Windows notification AUMID cannot exceed 128 characters.", nameof(identity));
        if (programsDirectory is not null && !Path.IsPathFullyQualified(programsDirectory))
            throw new ArgumentException("The Programs directory must be absolute.", nameof(programsDirectory));
        programsDirectory ??= ProgramsDirectory();
        programsDirectory = Path.GetFullPath(programsDirectory);
        var address = "file:" + Path.Combine(programsDirectory, identity.Identifier + ".lnk");
        var initialized = Initialize();
        INotificationShellLink? link = null;
        INotificationStream? stream = null;
        try
        {
            Marshal.ThrowExceptionForHR(CoCreateInstance(in ClassId, 0, 1, in LinkId, out link));
            Marshal.ThrowExceptionForHR(link.SetPath(identity.ExecutablePath));
            Marshal.ThrowExceptionForHR(link.SetArguments(string.Join(' ', identity.FixedArguments.Select(RegistrationPlans.QuoteWindows))));
            Marshal.ThrowExceptionForHR(link.SetWorkingDirectory(Path.GetDirectoryName(identity.ExecutablePath)!));
            Marshal.ThrowExceptionForHR(link.SetDescription(identity.DisplayName));
            // The installed target is exact; do not track a moved executable or serialize distributed tracking information.
            var tracking = (INotificationLinkDataList)link;
            Marshal.ThrowExceptionForHR(tracking.GetFlags(out var flags));
            Marshal.ThrowExceptionForHR(tracking.SetFlags(flags | 0x00340100));
            var properties = (INotificationPropertyStore)link;
            ShortcutPropVariant value = default;
            try
            {
                value.Pointer = Marshal.StringToCoTaskMemUni(identity.Identifier);
                value.Type = 31; // VT_LPWSTR; PropVariantClear owns this CoTaskMem allocation.
                Marshal.ThrowExceptionForHR(properties.SetValue(in AppIdKey, in value));
                Marshal.ThrowExceptionForHR(properties.Commit());
            }
            finally { PropVariantClear(ref value); }
            Marshal.ThrowExceptionForHR(CreateStreamOnHGlobal(0, 1, out stream));
            Marshal.ThrowExceptionForHR(((INotificationPersistStream)link).Save(stream, 1));
            Marshal.ThrowExceptionForHR(stream.Seek(0, 1, out var length));
            if (length is 0 or > 2 * 1024 * 1024) throw new InvalidDataException("Notification shortcut exceeds the registration size limit.");
            Marshal.ThrowExceptionForHR(GetHGlobalFromStream(stream, out var memory));
            var bytes = GlobalLock(memory);
            if (bytes == 0) throw new OutOfMemoryException("Could not read the shortcut stream.");
            try { return new RegistrationArtifact(address, new ReadOnlySpan<byte>((void*)bytes, (int)length).ToArray()); }
            finally { GlobalUnlock(memory); }
        }
        finally
        {
            Release(stream); Release(link);
            if (initialized) CoUninitialize();
        }
    }

    // Reads only the supplied owned artifact. Tests never open or resolve an existing user's shortcut.
    internal static (string Target, string Arguments, string Description, string ApplicationId) Read(ReadOnlySpan<byte> bytes)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (bytes.Length is 0 or > 2 * 1024 * 1024) throw new InvalidDataException("Invalid shortcut size.");
        var initialized = Initialize();
        INotificationShellLink? link = null;
        INotificationStream? stream = null;
        try
        {
            Marshal.ThrowExceptionForHR(CoCreateInstance(in ClassId, 0, 1, in LinkId, out link));
            Marshal.ThrowExceptionForHR(CreateStreamOnHGlobal(0, 1, out stream));
            fixed (byte* data = bytes)
            {
                Marshal.ThrowExceptionForHR(stream.Write((nint)data, (uint)bytes.Length, out var written));
                if (written != bytes.Length) throw new IOException("The shortcut stream write was incomplete.");
            }
            Marshal.ThrowExceptionForHR(stream.Seek(0, 0, out _));
            Marshal.ThrowExceptionForHR(((INotificationPersistStream)link).Load(stream));
            var target = stackalloc char[4097];
            var arguments = stackalloc char[32768];
            var description = stackalloc char[201];
            Marshal.ThrowExceptionForHR(link.GetPath((nint)target, 4097, 0, 4)); // SLGP_RAWPATH; never Resolve.
            Marshal.ThrowExceptionForHR(link.GetArguments((nint)arguments, 32768));
            Marshal.ThrowExceptionForHR(link.GetDescription((nint)description, 201));
            ShortcutPropVariant value = default;
            try
            {
                Marshal.ThrowExceptionForHR(((INotificationPropertyStore)link).GetValue(in AppIdKey, out value));
                if (value.Type != 31 || value.Pointer == 0) throw new InvalidDataException("The shortcut has no string AUMID.");
                return (new string(target), new string(arguments), new string(description), Marshal.PtrToStringUni(value.Pointer)!);
            }
            finally { PropVariantClear(ref value); }
        }
        finally
        {
            Release(stream); Release(link);
            if (initialized) CoUninitialize();
        }
    }

    private static string ProgramsDirectory()
    {
        var folder = new Guid("A77F5D77-2E2B-44C3-A6A2-ABA601054A51");
        Marshal.ThrowExceptionForHR(SHGetKnownFolderPath(in folder, 0, 0, out var value));
        try { return Marshal.PtrToStringUni(value) ?? throw new IOException("The Programs folder is unavailable."); }
        finally { Marshal.FreeCoTaskMem(value); }
    }
    private static bool Initialize()
    {
        var result = CoInitializeEx(0, 0);
        if (result < 0 && result != unchecked((int)0x80010106)) Marshal.ThrowExceptionForHR(result);
        return result >= 0;
    }
    private static void Release(object? value)
    {
        if (value is not ComObject native) return;
        // .NET 8 FinalRelease does not suppress the wrapper finalizer.
        GC.SuppressFinalize(native);
        native.FinalRelease();
    }
    [LibraryImport("ole32")] private static partial int CoInitializeEx(nint reserved, uint flags);
    [LibraryImport("ole32")] private static partial void CoUninitialize();
    [LibraryImport("ole32")] private static partial int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid,
        [MarshalUsing(typeof(UniqueComInterfaceMarshaller<INotificationShellLink>))] out INotificationShellLink link);
    [LibraryImport("ole32")] private static partial int CreateStreamOnHGlobal(nint memory, int deleteOnRelease,
        [MarshalUsing(typeof(UniqueComInterfaceMarshaller<INotificationStream>))] out INotificationStream stream);
    [LibraryImport("ole32")] private static partial int GetHGlobalFromStream(INotificationStream stream, out nint memory);
    [LibraryImport("ole32")] private static partial int PropVariantClear(ref ShortcutPropVariant value);
    [LibraryImport("shell32")] private static partial int SHGetKnownFolderPath(in Guid folder, uint flags, nint token, out nint path);
    [LibraryImport("kernel32", SetLastError = true)] private static partial nint GlobalLock(nint memory);
    [LibraryImport("kernel32")] private static partial int GlobalUnlock(nint memory);
}

[StructLayout(LayoutKind.Sequential)]
internal struct ShortcutPropertyKey { internal Guid Format; internal uint Id; }
[StructLayout(LayoutKind.Explicit, Size = 24)]
internal struct ShortcutPropVariant { [FieldOffset(0)] internal ushort Type; [FieldOffset(8)] internal nint Pointer; }

[GeneratedComInterface, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal partial interface INotificationShellLink
{
    [PreserveSig] int GetPath(nint path, int count, nint findData, uint flags);
    [PreserveSig] int GetIDList(out nint list);
    [PreserveSig] int SetIDList(nint list);
    [PreserveSig] int GetDescription(nint text, int count);
    [PreserveSig] int SetDescription([MarshalAs(UnmanagedType.LPWStr)] string text);
    [PreserveSig] int GetWorkingDirectory(nint text, int count);
    [PreserveSig] int SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string text);
    [PreserveSig] int GetArguments(nint text, int count);
    [PreserveSig] int SetArguments([MarshalAs(UnmanagedType.LPWStr)] string text);
    [PreserveSig] int GetHotkey(out ushort hotkey);
    [PreserveSig] int SetHotkey(ushort hotkey);
    [PreserveSig] int GetShowCmd(out int command);
    [PreserveSig] int SetShowCmd(int command);
    [PreserveSig] int GetIconLocation(nint path, int count, out int index);
    [PreserveSig] int SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
    [PreserveSig] int SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
    [PreserveSig] int Resolve(nint parent, uint flags);
    [PreserveSig] int SetPath([MarshalAs(UnmanagedType.LPWStr)] string path);
}
[GeneratedComInterface, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
internal partial interface INotificationPropertyStore
{
    [PreserveSig] int GetCount(out uint count);
    [PreserveSig] int GetAt(uint index, out ShortcutPropertyKey key);
    [PreserveSig] int GetValue(in ShortcutPropertyKey key, out ShortcutPropVariant value);
    [PreserveSig] int SetValue(in ShortcutPropertyKey key, in ShortcutPropVariant value);
    [PreserveSig] int Commit();
}
[GeneratedComInterface, Guid("00000109-0000-0000-C000-000000000046")]
internal partial interface INotificationPersistStream
{
    [PreserveSig] int GetClassID(out Guid id);
    [PreserveSig] int IsDirty();
    [PreserveSig] int Load(INotificationStream stream);
    [PreserveSig] int Save(INotificationStream stream, int clearDirty);
    [PreserveSig] int GetSizeMax(out ulong size);
}
[GeneratedComInterface, Guid("0000000C-0000-0000-C000-000000000046")]
internal partial interface INotificationStream
{
    [PreserveSig] int Read(nint buffer, uint count, out uint read);
    [PreserveSig] int Write(nint buffer, uint count, out uint written);
    [PreserveSig] int Seek(long move, uint origin, out ulong position);
}
[GeneratedComInterface, Guid("45E2B4AE-B1C3-11D0-B92F-00A0C90312E1")]
internal partial interface INotificationLinkDataList
{
    [PreserveSig] int AddDataBlock(nint block);
    [PreserveSig] int CopyDataBlock(uint signature, out nint block);
    [PreserveSig] int RemoveDataBlock(uint signature);
    [PreserveSig] int GetFlags(out uint flags);
    [PreserveSig] int SetFlags(uint flags);
}
