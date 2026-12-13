using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NetWiv.Desktop.Services;

public sealed partial class LinuxDesktopServices
{
    public async ValueTask<FileDialogResult> ShowFileDialogAsync(FileDialogOptions options, INativeWindowHandle? parent = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var operation = await dispatcher.InvokeAsync(() =>
        {
            VerifyAccess();
            var dialog = LinuxDialog.File(this, options, Parent(parent), token);
            dialogs.Add(dialog);
            dialog.Show();
            return dialog.Completion.Task;
        }, token);
        return (FileDialogResult)(await operation.ConfigureAwait(false));
    }
    public async ValueTask<MessageDialogResult> ShowMessageDialogAsync(MessageDialogOptions options, INativeWindowHandle? parent = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var operation = await dispatcher.InvokeAsync(() =>
        {
            VerifyAccess();
            var dialog = LinuxDialog.Message(this, options, Parent(parent), token);
            dialogs.Add(dialog);
            dialog.Show();
            return dialog.Completion.Task;
        }, token);
        return (MessageDialogResult)(await operation.ConfigureAwait(false));
    }
    private static nint Parent(INativeWindowHandle? parent)
    {
        if (parent is null) return 0;
        if (parent.Platform != "gtk3" || parent.Handle == 0) throw new ArgumentException("A live GTK parent is required.", nameof(parent));
        return parent.Handle;
    }

    private sealed partial class LinuxDialog
    {
        private readonly LinuxDesktopServices owner;
        private readonly CancellationToken token;
        private readonly bool file;
        private nint window, chooser, root;
        private ulong responseSignal, destroySignal;
        private CancellationTokenRegistration cancellation;
        private bool done;
        internal TaskCompletionSource<object> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private unsafe LinuxDialog(LinuxDesktopServices owner, string title, nint parent, CancellationToken token, bool file, nint nativeWindow = 0)
        {
            this.owner = owner; this.token = token; this.file = file;
            window = nativeWindow != 0 ? nativeWindow : LinuxDialogNative.gtk_dialog_new();
            LinuxDialogNative.gtk_window_set_title(window, title);
            LinuxDialogNative.gtk_window_set_modal(window, 1);
            if (parent != 0)
            {
                LinuxDialogNative.gtk_window_set_transient_for(window, parent);
                LinuxDialogNative.gtk_window_set_destroy_with_parent(window, 1);
            }
            root = GCHandle.ToIntPtr(GCHandle.Alloc(this));
            responseSignal = LinuxNative.g_signal_connect_data(window, "response", (nint)(delegate* unmanaged[Cdecl]<nint, int, nint, void>)&Response, root, 0, 0);
            destroySignal = LinuxNative.g_signal_connect_data(window, "destroy", (nint)(delegate* unmanaged[Cdecl]<nint, nint, void>)&Destroyed, root, 0, 0);
            cancellation = token.Register(() =>
            {
                try { owner.dispatcher.PostSystem(Cancel); }
                catch (InvalidOperationException error) { Completion.TrySetException(error); }
            });
        }
        internal static LinuxDialog File(LinuxDesktopServices owner, FileDialogOptions options, nint parent, CancellationToken token)
        {
            if (!Enum.IsDefined(options.Kind)) throw new ArgumentOutOfRangeException(nameof(options));
            foreach (var filter in options.Filters) foreach (var extension in filter.Extensions)
            {
                var suffix = extension.TrimStart('.');
                if (suffix.Length == 0 || suffix.Any(c => !char.IsAsciiLetterOrDigit(c))) throw new ArgumentException("Dialog extensions must contain only ASCII letters and digits.");
            }
            var dialog = new LinuxDialog(owner, options.Title ?? "Select file", parent, token, true);
            try
            {
                var action = options.Kind == FileDialogKind.SaveFile ? 1 : options.Kind is FileDialogKind.OpenFolder or FileDialogKind.OpenFolders ? 2 : 0;
                dialog.chooser = LinuxDialogNative.gtk_file_chooser_widget_new(action);
                LinuxDialogNative.gtk_file_chooser_set_select_multiple(dialog.chooser, options.Kind is FileDialogKind.OpenFiles or FileDialogKind.OpenFolders ? 1 : 0);
                if (options.Kind == FileDialogKind.SaveFile) LinuxDialogNative.gtk_file_chooser_set_do_overwrite_confirmation(dialog.chooser, 1);
                if (options.InitialDirectory is { } folder && LinuxDialogNative.gtk_file_chooser_set_current_folder(dialog.chooser, folder) == 0)
                    throw new IOException("The initial directory could not be selected.");
                if (options.SuggestedFileName is { } filename && options.Kind == FileDialogKind.SaveFile)
                    LinuxDialogNative.gtk_file_chooser_set_current_name(dialog.chooser, filename);
                foreach (var filter in options.Filters)
                {
                    var native = LinuxDialogNative.gtk_file_filter_new();
                    LinuxDialogNative.gtk_file_filter_set_name(native, filter.Name);
                    foreach (var extension in filter.Extensions)
                    {
                        var suffix = extension.TrimStart('.');
                        LinuxDialogNative.gtk_file_filter_add_pattern(native, "*." + suffix);
                    }
                    LinuxDialogNative.gtk_file_chooser_add_filter(dialog.chooser, native);
                }
                LinuxNative.gtk_container_add(LinuxDialogNative.gtk_dialog_get_content_area(dialog.window), dialog.chooser);
                LinuxDialogNative.gtk_dialog_add_button(dialog.window, "Cancel", -6);
                LinuxDialogNative.gtk_dialog_add_button(dialog.window, options.Kind == FileDialogKind.SaveFile ? "Save" : "Select", -3);
                return dialog;
            }
            catch { dialog.Finish(-6, false); throw; }
        }
        internal static LinuxDialog Message(LinuxDesktopServices owner, MessageDialogOptions options, nint parent, CancellationToken token)
        {
            options.ValidateLabels();
            if (!Enum.IsDefined(options.Icon) || !Enum.IsDefined(options.Buttons)) throw new ArgumentOutOfRangeException(nameof(options));
            var dialog = new LinuxDialog(owner, options.Title, parent, token, false);
            var label = LinuxDialogNative.gtk_label_new(options.Message);
            LinuxDialogNative.gtk_label_set_line_wrap(label, 1);
            var content = LinuxNative.gtk_box_new(0, 12);
            if (options.Icon != MessageDialogIcon.None)
            {
                var name = options.Icon == MessageDialogIcon.Information ? "dialog-information" : options.Icon == MessageDialogIcon.Warning ? "dialog-warning" : "dialog-error";
                LinuxNative.gtk_box_pack_start(content, LinuxDialogNative.gtk_image_new_from_icon_name(name, 6), 0, 0, 0);
            }
            LinuxNative.gtk_box_pack_start(content, label, 1, 1, 0);
            LinuxNative.gtk_container_add(LinuxDialogNative.gtk_dialog_get_content_area(dialog.window), content);
            if (options.Buttons is MessageDialogButtons.YesNo or MessageDialogButtons.YesNoCancel)
            {
                LinuxDialogNative.gtk_dialog_add_button(dialog.window, options.NoLabel ?? "No", -9);
                LinuxDialogNative.gtk_dialog_add_button(dialog.window, options.YesLabel ?? "Yes", -8);
            }
            else LinuxDialogNative.gtk_dialog_add_button(dialog.window, options.OkLabel ?? "OK", -5);
            if (options.Buttons is MessageDialogButtons.OkCancel or MessageDialogButtons.YesNoCancel)
                LinuxDialogNative.gtk_dialog_add_button(dialog.window, options.CancelLabel ?? "Cancel", -6);
            return dialog;
        }
        internal void Show() => LinuxNative.gtk_widget_show_all(window);
        internal void Cancel() => Finish(-6, true);
        private void Finish(int response, bool callerCancelled, bool alreadyDestroyed = false)
        {
            if (done) return;
            done = true;
            Action complete = () => Completion.TrySetResult(MessageDialogResult.Cancel);
            try
            {
                if (callerCancelled || token.IsCancellationRequested) complete = () => Completion.TrySetCanceled(token.IsCancellationRequested ? token : new CancellationToken(true));
                else if (openWithFile != 0)
                {
                    if (!alreadyDestroyed && response == -5) LaunchSelection(); // GTK_RESPONSE_OK
                }
                else if (file)
                {
                    List<string> paths = [];
                    if (!alreadyDestroyed && response == -3)
                    {
                        var list = LinuxDialogNative.gtk_file_chooser_get_filenames(chooser);
                        try
                        {
                            for (var item = list; item != 0; item = Marshal.ReadIntPtr(item, IntPtr.Size))
                            {
                                var value = Marshal.ReadIntPtr(item);
                                try { paths.Add(LinuxNative.Utf8(value)); } finally { LinuxNative.g_free(value); }
                            }
                        }
                        finally { LinuxDialogNative.g_slist_free(list); }
                    }
                    var result = new FileDialogResult(response == -3 ? DialogOutcome.Accepted : DialogOutcome.CancelledByUser, paths);
                    complete = () => Completion.TrySetResult(result);
                }
                else
                {
                    var result = response switch { -5 => MessageDialogResult.Ok, -8 => MessageDialogResult.Yes, -9 => MessageDialogResult.No, _ => MessageDialogResult.Cancel };
                    complete = () => Completion.TrySetResult(result);
                }
            }
            catch (Exception error) { complete = () => Completion.TrySetException(error); }
            finally
            {
                cancellation.Dispose();
                LinuxNative.g_signal_handler_disconnect(window, responseSignal);
                LinuxNative.g_signal_handler_disconnect(window, destroySignal);
                if (!alreadyDestroyed) LinuxNative.gtk_widget_destroy(window);
                if (openWithFile != 0) LinuxNative.g_object_unref(openWithFile);
                window = 0;
                GCHandle.FromIntPtr(root).Free(); root = 0;
                owner.dialogs.Remove(this);
                menuReference?.Dispose(); menuReference = null;
            }
            complete(); // Native widgets/icons and retained snapshot pins are gone before terminal observation.
        }
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void Response(nint widget, int response, nint data)
        {
        using var scope = UiExecutionContext.Suppress();
            var state = (LinuxDialog)GCHandle.FromIntPtr(data).Target!;
            try { state.owner.dispatcher.PostSystem(() => state.Finish(response, false)); } catch { }
        }
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void Destroyed(nint widget, nint data)
        {
        using var scope = UiExecutionContext.Suppress();
            var state = (LinuxDialog)GCHandle.FromIntPtr(data).Target!;
            state.Finish(-6, false, true);
        }
    }
}
internal static partial class LinuxDialogNative
{
    [LibraryImport(LinuxNative.Gtk)] internal static partial nint gtk_dialog_new();
    [LibraryImport(LinuxNative.Gtk, StringMarshalling = StringMarshalling.Utf8)] internal static partial void gtk_window_set_title(nint window, string title);
    [LibraryImport(LinuxNative.Gtk)] internal static partial void gtk_window_set_modal(nint window, int modal);
    [LibraryImport(LinuxNative.Gtk)] internal static partial void gtk_window_set_transient_for(nint window, nint parent);
    [LibraryImport(LinuxNative.Gtk)] internal static partial void gtk_window_set_destroy_with_parent(nint window, int value);
    [LibraryImport(LinuxNative.Gtk)] internal static partial nint gtk_dialog_get_content_area(nint dialog);
    [LibraryImport(LinuxNative.Gtk, StringMarshalling = StringMarshalling.Utf8)] internal static partial nint gtk_dialog_add_button(nint dialog, string text, int response);
    [LibraryImport(LinuxNative.Gtk, StringMarshalling = StringMarshalling.Utf8)] internal static partial nint gtk_label_new(string text);
    [LibraryImport(LinuxNative.Gtk)] internal static partial void gtk_label_set_line_wrap(nint label, int wrap);
    [LibraryImport(LinuxNative.Gtk, StringMarshalling = StringMarshalling.Utf8)] internal static partial nint gtk_image_new_from_icon_name(string icon, int size);
    [LibraryImport(LinuxNative.Gtk)] internal static partial nint gtk_file_chooser_widget_new(int action);
    [LibraryImport(LinuxNative.Gtk)] internal static partial void gtk_file_chooser_set_select_multiple(nint chooser, int multiple);
    [LibraryImport(LinuxNative.Gtk)] internal static partial void gtk_file_chooser_set_do_overwrite_confirmation(nint chooser, int value);
    [LibraryImport(LinuxNative.Gtk, StringMarshalling = StringMarshalling.Utf8)] internal static partial int gtk_file_chooser_set_current_folder(nint chooser, string folder);
    [LibraryImport(LinuxNative.Gtk, StringMarshalling = StringMarshalling.Utf8)] internal static partial void gtk_file_chooser_set_current_name(nint chooser, string name);
    [LibraryImport(LinuxNative.Gtk)] internal static partial nint gtk_file_filter_new();
    [LibraryImport(LinuxNative.Gtk, StringMarshalling = StringMarshalling.Utf8)] internal static partial void gtk_file_filter_set_name(nint filter, string name);
    [LibraryImport(LinuxNative.Gtk, StringMarshalling = StringMarshalling.Utf8)] internal static partial void gtk_file_filter_add_pattern(nint filter, string pattern);
    [LibraryImport(LinuxNative.Gtk)] internal static partial void gtk_file_chooser_add_filter(nint chooser, nint filter);
    [LibraryImport(LinuxNative.Gtk)] internal static partial nint gtk_file_chooser_get_filenames(nint chooser);
    [LibraryImport(LinuxNative.Glib)] internal static partial void g_slist_free(nint list);
}
