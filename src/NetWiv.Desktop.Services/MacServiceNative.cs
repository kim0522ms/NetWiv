using System.Runtime.InteropServices;

namespace NetWiv.Desktop.Services;

internal static unsafe partial class MacServiceNative
{
    private const string Library = "netwiv-apple";
    static MacServiceNative() => AppleLibrary.Configure(typeof(MacServiceNative).Assembly);

    [LibraryImport(Library, EntryPoint = "nw_apple_abi_version")]
    internal static partial uint AbiVersion();
    [LibraryImport(Library, EntryPoint = "nw_apple_is_main_thread")]
    internal static partial int IsMainThread();
    [LibraryImport(Library, EntryPoint = "nw_apple_services_create")]
    internal static partial nint Create(delegate* unmanaged[Cdecl]<nint, long, int, void> action,
        delegate* unmanaged[Cdecl]<nint, ulong, long, void> completion,
        delegate* unmanaged[Cdecl]<nint, ulong, int, nuint, nint, void> files, nint context);
    [LibraryImport(Library, EntryPoint = "nw_apple_services_dock_progress")]
    internal static partial int DockProgress(nint services, int state, double value);
    [LibraryImport(Library, EntryPoint = "nw_apple_services_release")]
    internal static partial void Release(nint services);
    [LibraryImport(Library, EntryPoint = "nw_apple_services_about_set")]
    internal static partial int AboutSet(nint services, delegate* unmanaged[Cdecl]<nint, nint, long, ulong, int, int> callback);
    [LibraryImport(Library, EntryPoint = "nw_apple_services_about_cancel")]
    internal static partial int AboutCancel(nint services, ulong operation);
    [LibraryImport(Library, EntryPoint = "nw_apple_services_wake")]
    internal static partial void Wake(nint services);
    [LibraryImport(Library, EntryPoint = "nw_apple_services_cancel_status_menus")]
    internal static partial int CancelStatusMenus(nint services);
    [LibraryImport(Library, EntryPoint = "nw_apple_menu_create", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial nint MenuCreate(string title);
    [LibraryImport(Library, EntryPoint = "nw_apple_menu_item_create", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial nint MenuItemCreate(nint services, long identifier, string title, int enabled, int check,
        int separator, string key, ulong modifiers, int role);
    [LibraryImport(Library, EntryPoint = "nw_apple_menu_append")]
    internal static partial int MenuAppend(nint menu, nint item, nint submenu);
    [LibraryImport(Library, EntryPoint = "nw_apple_menu_item_image")]
    internal static partial int MenuItemImage(nint item, byte* pixels, int width, int height);
    [LibraryImport(Library, EntryPoint = "nw_apple_menu_item_about", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int MenuItemAbout(nint item, string? name, string? version, string? shortVersion,
        string? credits, string? website, string? websiteLabel, byte* pixels, int width, int height);
    [LibraryImport(Library, EntryPoint = "nw_apple_menu_item_release")]
    internal static partial void MenuItemRelease(nint item);
    [LibraryImport(Library, EntryPoint = "nw_apple_menu_release")]
    internal static partial void MenuRelease(nint menu);
    [LibraryImport(Library, EntryPoint = "nw_apple_menu_attach")]
    internal static partial nint MenuAttach(nint services, nint window, nint menu);
    [LibraryImport(Library, EntryPoint = "nw_apple_menu_activate")]
    internal static partial int MenuActivate(nint attachment);
    [LibraryImport(Library, EntryPoint = "nw_apple_menu_popup")]
    internal static partial int MenuPopup(nint menu, nint window, int hasPosition, int x, int y);
    [LibraryImport(Library, EntryPoint = "nw_apple_menu_detach")]
    internal static partial int MenuDetach(nint attachment);
    [LibraryImport(Library, EntryPoint = "nw_apple_status_create", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial nint StatusCreate(nint services, long identifier, string title, string tooltip,
        byte* pixels, int width, int height);
    [LibraryImport(Library, EntryPoint = "nw_apple_status_update", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int StatusUpdate(nint status, string title, string tooltip, nint menu, int visible);
    [LibraryImport(Library, EntryPoint = "nw_apple_status_popup")]
    internal static partial int StatusPopup(nint status, nint menu);
    [LibraryImport(Library, EntryPoint = "nw_apple_status_image")]
    internal static partial int StatusImage(nint status, byte* pixels, int width, int height);
    [LibraryImport(Library, EntryPoint = "nw_apple_status_rectangle")]
    internal static partial int StatusRectangle(nint status, out double x, out double y, out double width, out double height);
    [StructLayout(LayoutKind.Sequential)]
    internal struct StatusPointerData
    {
        internal int Kind, Button, State, HasRectangle;
        internal double X, Y, RectangleX, RectangleY, RectangleWidth, RectangleHeight;
    }
    [LibraryImport(Library, EntryPoint = "nw_apple_status_pointer_set")]
    internal static partial int StatusPointerSet(nint status, delegate* unmanaged[Cdecl]<nint, long, StatusPointerData*, void> callback, nint context);
    [LibraryImport(Library, EntryPoint = "nw_apple_status_release")]
    internal static partial int StatusRelease(nint status);
    [LibraryImport(Library, EntryPoint = "nw_apple_hotkey_register")]
    internal static partial nint HotkeyRegister(nint services, long identifier, uint key, uint modifiers, out int error);
    [LibraryImport(Library, EntryPoint = "nw_apple_hotkey_release")]
    internal static partial int HotkeyRelease(nint hotkey);
    [LibraryImport(Library, EntryPoint = "nw_apple_keycode_for_character", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int KeycodeForCharacter(string character, out uint keycode);
    [LibraryImport(Library, EntryPoint = "nw_apple_pasteboard_read")]
    internal static partial nint PasteboardRead(int format, out nuint length, out int present);
    [LibraryImport(Library, EntryPoint = "nw_apple_pasteboard_clear")]
    internal static partial int PasteboardClear();
    [LibraryImport(Library, EntryPoint = "nw_apple_pasteboard_write")]
    internal static partial int PasteboardWrite(int format, byte* bytes, nuint length);
    [LibraryImport(Library, EntryPoint = "nw_apple_pasteboard_write_image")]
    internal static partial int PasteboardWriteImage(byte* pixels, int width, int height);
    [LibraryImport(Library, EntryPoint = "nw_apple_pasteboard_read_image")]
    internal static partial nint PasteboardReadImage(out int width, out int height, out nuint length, out int present);
    [LibraryImport(Library, EntryPoint = "nw_apple_image_decode")]
    internal static partial nint ImageDecode(byte* bytes, nuint length, out int width, out int height, out nuint outputLength);
    [LibraryImport(Library, EntryPoint = "nw_apple_string_free")]
    internal static partial void Free(nint bytes);
    [LibraryImport(Library, EntryPoint = "nw_apple_file_dialog", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial nint FileDialog(nint services, ulong operation, nint parent, int kind,
        string title, string directory, string filename, string extensions);
    [LibraryImport(Library, EntryPoint = "nw_apple_message_dialog", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial nint MessageDialog(nint services, ulong operation, nint parent, string title,
        string message, int buttons, int icon, string okLabel, string cancelLabel, string yesLabel, string noLabel);
    [LibraryImport(Library, EntryPoint = "nw_apple_dialog_cancel")]
    internal static partial void DialogCancel(nint dialog);
    [LibraryImport(Library, EntryPoint = "nw_apple_dialog_release")]
    internal static partial void DialogRelease(nint dialog);
    [LibraryImport(Library, EntryPoint = "nw_apple_notification_permission")]
    internal static partial int NotificationPermission(nint services, ulong operation);
    [LibraryImport(Library, EntryPoint = "nw_apple_notification_submit", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int NotificationSubmit(nint services, ulong operation, string applicationId,
        string identifier, string title, string body, int soundMode, string soundName, int foregroundMode);
    [LibraryImport(Library, EntryPoint = "nw_apple_directory")]
    internal static partial nint Directory(int kind);
}
