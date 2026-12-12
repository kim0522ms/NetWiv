using System.Runtime.InteropServices;

namespace NetWiv.Desktop.Services;

internal static partial class LinuxNative
{
    internal const string Gtk = "libgtk-3.so.0", GObject = "libgobject-2.0.so.0", Glib = "libglib-2.0.so.0", Gio = "libgio-2.0.so.0";
    [LibraryImport(GObject)] internal static partial nint g_object_ref(nint value);
    [LibraryImport(GObject)] internal static partial nint g_object_ref_sink(nint value);
    [LibraryImport(GObject)] internal static partial void g_object_unref(nint value);
    [LibraryImport(GObject, StringMarshalling = StringMarshalling.Utf8)] internal static partial ulong g_signal_connect_data(nint obj, string name, nint callback, nint data, nint destroy, int flags);
    [LibraryImport(GObject)] internal static partial void g_signal_handler_disconnect(nint obj, ulong id);
    [LibraryImport(Gtk)] internal static partial nint gtk_bin_get_child(nint widget);
    [LibraryImport(Gtk)] internal static partial nint gtk_box_new(int orientation, int spacing);
    [LibraryImport(Gtk)] internal static partial void gtk_box_pack_start(nint box, nint widget, int expand, int fill, uint padding);
    [LibraryImport(Gtk)] internal static partial void gtk_container_add(nint parent, nint child);
    [LibraryImport(Gtk)] internal static partial void gtk_container_remove(nint parent, nint child);
    [LibraryImport(Gtk)] internal static partial void gtk_widget_show_all(nint widget);
    [LibraryImport(Gtk)] internal static partial void gtk_widget_show(nint widget);
    [LibraryImport(Gtk)] internal static partial void gtk_widget_destroy(nint widget);
    [LibraryImport(Gtk)] internal static partial nint gtk_menu_bar_new();
    [LibraryImport(Gtk)] internal static partial nint gtk_menu_new();
    [LibraryImport(Gtk, StringMarshalling = StringMarshalling.Utf8)] internal static partial nint gtk_menu_item_new_with_label(string label);
    [LibraryImport(Gtk, StringMarshalling = StringMarshalling.Utf8)] internal static partial nint gtk_check_menu_item_new_with_label(string label);
    [LibraryImport(Gtk)] internal static partial nint gtk_separator_menu_item_new();
    [LibraryImport(Gtk)] internal static partial void gtk_check_menu_item_set_active(nint item, int active);
    [LibraryImport(Gtk)] internal static partial void gtk_menu_item_set_submenu(nint item, nint menu);
    [LibraryImport(Gtk)] internal static partial void gtk_menu_shell_append(nint menu, nint item);
    [LibraryImport(Gtk)] internal static partial void gtk_widget_set_sensitive(nint widget, int sensitive);
    [LibraryImport(Gtk)] internal static partial nint gtk_accel_group_new();
    [LibraryImport(Gtk)] internal static partial void gtk_window_add_accel_group(nint window, nint group);
    [LibraryImport(Gtk)] internal static partial void gtk_window_remove_accel_group(nint window, nint group);
    [LibraryImport(Gtk, StringMarshalling = StringMarshalling.Utf8)] internal static partial void gtk_widget_add_accelerator(nint widget, string signal, nint group, uint key, uint modifiers, int flags);
    [LibraryImport("libgdk-3.so.0", StringMarshalling = StringMarshalling.Utf8)] internal static partial uint gdk_keyval_from_name(string name);
    [LibraryImport("libgdk-3.so.0")] internal static partial nint gdk_display_get_default();
    [LibraryImport(GObject)] internal static partial nint g_type_name_from_instance(nint instance);
    [LibraryImport(Gtk, StringMarshalling = StringMarshalling.Utf8)] internal static partial nint gtk_clipboard_get(nint selection);
    [LibraryImport("libgdk-3.so.0", StringMarshalling = StringMarshalling.Utf8)] internal static partial nint gdk_atom_intern(string name, int onlyIfExists);
    [LibraryImport(Gtk, StringMarshalling = StringMarshalling.Utf8)] internal static partial void gtk_clipboard_set_text(nint clipboard, string text, int length);
    [LibraryImport(Gtk)] internal static partial void gtk_clipboard_request_text(nint clipboard, nint callback, nint data);
    [LibraryImport(Gtk)] internal static partial void gtk_clipboard_request_contents(nint clipboard, nint target, nint callback, nint data);
    [LibraryImport(Gtk)] internal static partial int gtk_clipboard_set_with_data(nint clipboard, nint targets, uint count, nint get, nint clear, nint data);
    [LibraryImport(Gtk)] internal static partial void gtk_clipboard_clear(nint clipboard);
    [LibraryImport(Gtk)] internal static partial int gtk_selection_data_get_length(nint data);
    [LibraryImport(Gtk)] internal static partial nint gtk_selection_data_get_data(nint data);
    [LibraryImport(Gtk)] internal static partial void gtk_selection_data_set(nint selection, nint type, int format, nint data, int length);
    [LibraryImport(Gtk)] internal static partial void gtk_clipboard_set_image(nint clipboard, nint pixbuf);
    [LibraryImport(Gtk)] internal static partial void gtk_clipboard_request_image(nint clipboard, nint callback, nint data);
    [LibraryImport("libgdk_pixbuf-2.0.so.0")] internal static partial nint gdk_pixbuf_new(int colorspace, int alpha, int bits, int width, int height);
    [LibraryImport("libgdk_pixbuf-2.0.so.0")] internal static partial nint gdk_pixbuf_get_pixels(nint pixbuf);
    [LibraryImport("libgdk_pixbuf-2.0.so.0")] internal static partial int gdk_pixbuf_get_width(nint pixbuf);
    [LibraryImport("libgdk_pixbuf-2.0.so.0")] internal static partial int gdk_pixbuf_get_height(nint pixbuf);
    [LibraryImport("libgdk_pixbuf-2.0.so.0")] internal static partial int gdk_pixbuf_get_rowstride(nint pixbuf);
    [LibraryImport("libgdk_pixbuf-2.0.so.0")] internal static partial int gdk_pixbuf_get_n_channels(nint pixbuf);
    [LibraryImport("libgdk_pixbuf-2.0.so.0")] internal static partial int gdk_pixbuf_get_has_alpha(nint pixbuf);
    [LibraryImport(Glib)] internal static partial void g_free(nint memory);
    [LibraryImport(Glib)] internal static partial void g_error_free(nint error);
    [LibraryImport(Gio)] internal static partial nint g_cancellable_new();
    [LibraryImport(Gio)] internal static partial void g_cancellable_cancel(nint cancellable);
    [LibraryImport(Gio)] internal static partial nint g_bus_get_sync(int type, nint cancellable, out nint error);
    [LibraryImport(Gio)] internal static partial void g_dbus_connection_set_exit_on_close(nint connection, int enabled);
    [LibraryImport(Gio)] internal static partial nint g_dbus_error_get_remote_error(nint error);
    [LibraryImport(Glib, StringMarshalling = StringMarshalling.Utf8)] internal static partial nint g_variant_parse(nint type, string text, nint limit, nint end, out nint error);
    [LibraryImport(Glib)] internal static partial void g_variant_unref(nint variant);
    [LibraryImport(Glib)] internal static partial nint g_variant_ref_sink(nint variant);
    [LibraryImport(Glib)] internal static partial nint g_variant_get_child_value(nint variant, nuint index);
    [LibraryImport(Glib)] internal static partial uint g_variant_get_uint32(nint variant);
    [LibraryImport(Glib)] internal static partial int g_variant_get_boolean(nint variant);
    [LibraryImport(Glib)] internal static partial nint g_variant_get_string(nint variant, out nuint length);
    [LibraryImport(Gio, StringMarshalling = StringMarshalling.Utf8)] internal static partial nint g_dbus_connection_call_sync(nint connection, string bus, string path, string iface, string method, nint parameters, nint replyType, int flags, int timeout, nint cancellable, out nint error);
    internal static string Utf8(nint value) => Marshal.PtrToStringUTF8(value) ?? "";
    internal static Exception Error(nint error, string operation)
    {
        if (error == 0) return new InvalidOperationException(operation + " failed.");
        var message = Utf8(Marshal.ReadIntPtr(error, 8));
        g_error_free(error);
        return new InvalidOperationException(operation + ": " + message);
    }
}
