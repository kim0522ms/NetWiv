using System.Runtime.InteropServices;

namespace NetWiv.Desktop.Services;

public sealed partial class LinuxDesktopServices
{
    private void ShowMenuAbout(MenuSnapshot snapshot, long id, nint parent)
    {
        VerifyAccess();
        var reference = Menus.RetainAbout(snapshot, id);
        try
        {
            MenuEntry Find(IEnumerable<MenuEntry> entries)
            {
                foreach (var entry in entries) { if (entry.Id == id) return entry; if (entry.Children.Length != 0) { var child = Find(entry.Children); if (child is not null) return child; } }
                return null!;
            }
            var dialog = LinuxDialog.About(this, Find(snapshot.Items).Options.About ?? new AboutMetadata(), parent);
            dialog.menuReference = reference;
            dialogs.Add(dialog);
            dialog.Show();
            _ = ObserveAbout(dialog.Completion.Task);
        }
        catch { reference.Dispose(); throw; }
    }
    private async Task ObserveAbout(Task<object> operation)
    {
        try { await operation.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception error) { Menus.ReportActionFailure(error); }
    }

    private sealed partial class LinuxDialog
    {
        internal IDisposable? menuReference;
        internal static LinuxDialog About(LinuxDesktopServices owner, AboutMetadata metadata, nint parent)
        {
            metadata.Validate();
            var window = LinuxAboutNative.gtk_about_dialog_new();
            if (window == 0) throw new InvalidOperationException("GTK could not create an About dialog.");
            LinuxDialog? dialog = null;
            try
            {
                dialog = new LinuxDialog(owner, metadata.Name is { } name ? "About " + name : "About", parent, default, false, window);
                if (metadata.Name is { } program) LinuxAboutNative.gtk_about_dialog_set_program_name(window, program);
                if (metadata.FullVersion is { } version) LinuxAboutNative.gtk_about_dialog_set_version(window, version);
                if (metadata.Comments is { } comments) LinuxAboutNative.gtk_about_dialog_set_comments(window, comments);
                if (metadata.Copyright is { } copyright) LinuxAboutNative.gtk_about_dialog_set_copyright(window, copyright);
                if (metadata.License is { } license) LinuxAboutNative.gtk_about_dialog_set_license(window, license);
                if (metadata.Website is { } website) LinuxAboutNative.gtk_about_dialog_set_website(window, website);
                if (metadata.WebsiteLabel is { } label) LinuxAboutNative.gtk_about_dialog_set_website_label(window, label);
                Strings(metadata.Authors, values => LinuxAboutNative.gtk_about_dialog_set_authors(window, values));
                if (metadata.Credits is { } credits) Strings([credits], values => LinuxAboutNative.gtk_about_dialog_add_credit_section(window, "Credits", values));
                if (metadata.Icon is { } icon)
                {
                    var pixbuf = CreatePixbuf(icon);
                    try { LinuxAboutNative.gtk_about_dialog_set_logo(window, pixbuf); }
                    finally { LinuxNative.g_object_unref(pixbuf); }
                }
                return dialog;
            }
            catch
            {
                if (dialog is not null) dialog.Cancel(); else LinuxNative.gtk_widget_destroy(window);
                throw;
            }
        }
        private static unsafe void Strings(IReadOnlyList<string> text, Action<nint> apply)
        {
            var native = new nint[text.Count + 1];
            try
            {
                for (var i = 0; i < text.Count; i++) native[i] = Marshal.StringToCoTaskMemUTF8(text[i]);
                fixed (nint* values = native) apply((nint)values);
            }
            finally { foreach (var value in native) Marshal.FreeCoTaskMem(value); }
        }
    }
}

internal static partial class LinuxAboutNative
{
    [LibraryImport(LinuxNative.Gtk)] internal static partial nint gtk_about_dialog_new();
    [LibraryImport(LinuxNative.Gtk, StringMarshalling = StringMarshalling.Utf8)] internal static partial void gtk_about_dialog_set_program_name(nint dialog, string value);
    [LibraryImport(LinuxNative.Gtk, StringMarshalling = StringMarshalling.Utf8)] internal static partial void gtk_about_dialog_set_version(nint dialog, string value);
    [LibraryImport(LinuxNative.Gtk, StringMarshalling = StringMarshalling.Utf8)] internal static partial void gtk_about_dialog_set_comments(nint dialog, string value);
    [LibraryImport(LinuxNative.Gtk, StringMarshalling = StringMarshalling.Utf8)] internal static partial void gtk_about_dialog_set_copyright(nint dialog, string value);
    [LibraryImport(LinuxNative.Gtk, StringMarshalling = StringMarshalling.Utf8)] internal static partial void gtk_about_dialog_set_license(nint dialog, string value);
    [LibraryImport(LinuxNative.Gtk, StringMarshalling = StringMarshalling.Utf8)] internal static partial void gtk_about_dialog_set_website(nint dialog, string value);
    [LibraryImport(LinuxNative.Gtk, StringMarshalling = StringMarshalling.Utf8)] internal static partial void gtk_about_dialog_set_website_label(nint dialog, string value);
    [LibraryImport(LinuxNative.Gtk)] internal static partial void gtk_about_dialog_set_authors(nint dialog, nint authors);
    [LibraryImport(LinuxNative.Gtk, StringMarshalling = StringMarshalling.Utf8)] internal static partial void gtk_about_dialog_add_credit_section(nint dialog, string name, nint people);
    [LibraryImport(LinuxNative.Gtk)] internal static partial void gtk_about_dialog_set_logo(nint dialog, nint pixbuf);
    [LibraryImport(LinuxNative.Gtk)] internal static partial int gtk_widget_is_sensitive(nint widget);
}
