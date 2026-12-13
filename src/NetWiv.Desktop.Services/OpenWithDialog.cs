using System.Runtime.InteropServices;

namespace NetWiv.Desktop.Services;

internal static class OpenWithFile
{
    internal static string Validate(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        if (filePath.Contains('\0') || !Path.IsPathFullyQualified(filePath))
            throw new ArgumentException("An absolute file path is required.", nameof(filePath));
        var path = Path.GetFullPath(filePath);
        if (!File.Exists(path)) throw new FileNotFoundException("Open With requires an existing file.", path);
        return path;
    }
}

public sealed unsafe partial class WindowsDesktopServices : IOpenWithDialog
{
    public ValueTask ShowOpenWithDialogAsync(string filePath, INativeWindowHandle? parent = null, CancellationToken beforeAdmission = default)
        => Dialogs.ShowOpenWithAsync(this, filePath, parent, beforeAdmission);
}

internal sealed partial class WindowsDialogManager
{
    internal async ValueTask ShowOpenWithAsync(WindowsDesktopServices services, string filePath, INativeWindowHandle? parent, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var path = OpenWithFile.Validate(filePath);
        var owner = Parent(parent);
        await ui.InvokeAsync(() =>
        {
            services.VerifyAccess();
            return OpenWith(owner.Validate(), path);
        }, token).ConfigureAwait(false);
    }

    private static unsafe bool OpenWith(nint owner, string path)
    {
        fixed (char* file = path)
        {
            var info = new OpenAsInfo { File = file, Flags = 4 }; // OAIF_EXEC, a single file, no registration request.
            var hr = SHOpenWithDialog(owner, &info);
            if (hr != unchecked((int)0x800704C7)) Marshal.ThrowExceptionForHR(hr);
            return true;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct OpenAsInfo { internal char* File, Class; internal uint Flags; }
    [LibraryImport("shell32.dll")]
    private static unsafe partial int SHOpenWithDialog(nint owner, OpenAsInfo* info);
}

public sealed partial class LinuxDesktopServices : IOpenWithDialog
{
    public async ValueTask ShowOpenWithDialogAsync(string filePath, INativeWindowHandle? parent = null, CancellationToken beforeAdmission = default)
    {
        beforeAdmission.ThrowIfCancellationRequested();
        var path = OpenWithFile.Validate(filePath);
        var operation = await dispatcher.InvokeAsync(() =>
        {
            VerifyAccess();
            var dialog = LinuxDialog.OpenWith(this, path, Parent(parent));
            dialogs.Add(dialog);
            dialog.Show();
            return dialog.Completion.Task;
        }, beforeAdmission).ConfigureAwait(false);
        await operation.ConfigureAwait(false);
    }

    private sealed partial class LinuxDialog
    {
        private nint openWithFile;

        internal static LinuxDialog OpenWith(LinuxDesktopServices owner, string path, nint parent)
        {
            var file = LinuxDialogNative.g_file_new_for_path(path);
            try
            {
                var window = LinuxDialogNative.gtk_app_chooser_dialog_new(parent, 0, file);
                if (window == 0) throw new InvalidOperationException("GTK could not open the application chooser.");
                return new LinuxDialog(owner, "Open With", parent, default, false, window) { openWithFile = file };
            }
            catch { LinuxNative.g_object_unref(file); throw; }
        }

        private unsafe void LaunchSelection()
        {
            var app = LinuxDialogNative.gtk_app_chooser_get_app_info(window);
            if (app == 0) throw new InvalidOperationException("No application was selected.");
            try
            {
                nint* files = stackalloc nint[] { openWithFile, 0, 0 }; // One GList node, synchronous launch.
                if (LinuxDialogNative.g_app_info_launch(app, (nint)files, 0, out var error) == 0)
                    throw LinuxNative.Error(error, "Launch selected application");
            }
            finally { LinuxNative.g_object_unref(app); }
        }
    }
}

internal static partial class LinuxDialogNative
{
    [LibraryImport(LinuxNative.Gio, StringMarshalling = StringMarshalling.Utf8)] internal static partial nint g_file_new_for_path(string path);
    [LibraryImport(LinuxNative.Gtk)] internal static partial nint gtk_app_chooser_dialog_new(nint parent, int flags, nint file);
    [LibraryImport(LinuxNative.Gtk)] internal static partial nint gtk_app_chooser_get_app_info(nint chooser);
    [LibraryImport(LinuxNative.Gio)] internal static partial int g_app_info_launch(nint app, nint files, nint context, out nint error);
}
