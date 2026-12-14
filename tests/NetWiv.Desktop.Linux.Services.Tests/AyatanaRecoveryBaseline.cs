using System.Runtime.ExceptionServices;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NetWiv.Desktop.Services;

// Direct public GTK/Ayatana calls only: no Desktop backend, dispatcher, WebKit,
// menu driver or service instance. Kept as a functional native-library baseline
// for the same owned watcher restart exercised by --interaction.
internal static partial class AyatanaRecoveryBaseline
{
    internal static void Run(bool statusNotifierOnly)
    {
        if (Environment.GetEnvironmentVariable("NETWIV_TEST_INTERACTION_SESSION") is null)
            throw new InvalidOperationException("Use the dedicated interaction helper.");
        // Keep the session connection alive across the watcher's asynchronous startup.
        using var sessionBus = new LinuxBus(CancellationToken.None);
        var panel = OwnedInteractionPanel.StartAsync().GetAwaiter().GetResult();
        if (gtk_init_check(0, 0) == 0) throw new InvalidOperationException("The private GTK display is unavailable.");
        var loop = g_main_loop_new(0, 0);
        var menu = LinuxNative.gtk_menu_new();
        LinuxNative.g_object_ref_sink(menu);
        var entry = LinuxNative.gtk_check_menu_item_new_with_label("Synthetic baseline menu");
        LinuxNative.gtk_check_menu_item_set_active(entry, 1);
        LinuxNative.gtk_menu_shell_append(menu, entry);
        LinuxNative.gtk_widget_show_all(menu);
        var indicator = statusNotifierOnly ? LinuxStatusNotifierIndicator.Create("netwiv-synthetic-baseline", "dialog-information")
            : LinuxTrayNative.app_indicator_new("netwiv-synthetic-baseline", "dialog-information", 0);
        LinuxTrayNative.app_indicator_set_menu(indicator, menu);
        LinuxTrayNative.app_indicator_set_status(indicator, 1);
        Exception? failure = null;
        var exercise = Task.Run(async () =>
        {
            try
            {
                await LinuxInteractionChecks.Eventually(async () => (await InteractionBus.Items()).Length == 1, "direct Ayatana registration");
                var item = (await InteractionBus.Items()).Single();
                var point = await InteractionInput.PanelPoint(panel.ProcessId);
                InteractionInput.Click(point.X, point.Y);
                await InteractionInput.WaitForPopup();
                InteractionInput.Keys(0xff50); InteractionInput.Keys(0xff0d);
                await InteractionInput.WaitForPopup(false);
                var menuPath = await InteractionBus.ItemProperty(item, "Menu");
                await LinuxInteractionChecks.Eventually(async () => (await InteractionBus.Layout(item, menuPath)).Find("Synthetic baseline menu").Toggle == 0,
                    "direct Ayatana native menu selection");
                for (var restart = 0; restart < (statusNotifierOnly ? 6 : 2); restart++)
                {
                    var expected = restart % 2 == 0 ? "Active" : "Passive";
                    await LinuxInteractionChecks.Eventually(async () => await InteractionBus.ItemProperty(item, "Status") == expected,
                        "Ayatana state before restarting the watcher");
                    var previous = await InteractionBus.WatcherOwner();
                    await panel.RestartAsync();
                    await LinuxInteractionChecks.Eventually(async () => (await InteractionBus.Items()).Contains(item), "direct Ayatana watcher recovery");
                    if (previous == await InteractionBus.WatcherOwner()) throw new InvalidOperationException("The owned watcher was not replaced.");
                    if (await InteractionBus.ItemProperty(item, "Status") != expected)
                        throw new InvalidOperationException("The baseline lost its requested visibility during watcher replacement.");
                    if (restart > 0)
                    {
                        var currentMenu = await InteractionBus.ItemProperty(item, "Menu");
                        if (await InteractionBus.ItemProperty(item, "IconName") != "dialog-warning" ||
                            !(await InteractionBus.Layout(item, currentMenu)).Find("Synthetic updated baseline").Visible)
                            throw new InvalidOperationException("The baseline lost its updated icon/menu during watcher replacement.");
                    }
                    Console.WriteLine("PASS: direct GTK/Ayatana same-item registration after owned watcher restart");
                    if (restart % 2 == 0)
                    {
                        await OnUi(() =>
                        {
                            LinuxTrayNative.app_indicator_set_status(indicator, 0);
                            var next = LinuxNative.gtk_menu_new(); LinuxNative.g_object_ref_sink(next);
                            LinuxNative.gtk_menu_shell_append(next, LinuxNative.gtk_menu_item_new_with_label("Synthetic updated baseline"));
                            LinuxNative.gtk_widget_show_all(next);
                            LinuxTrayNative.app_indicator_set_menu(indicator, next);
                            LinuxNative.gtk_widget_destroy(menu); LinuxNative.g_object_unref(menu); menu = next;
                            LinuxTrayNative.app_indicator_set_icon_full(indicator, "dialog-warning", "Synthetic updated icon");
                        });
                    }
                    else await OnUi(() => LinuxTrayNative.app_indicator_set_status(indicator, 1));
                }
                await LinuxInteractionChecks.Eventually(async () => await InteractionBus.ItemProperty(item, "Status") == "Active",
                    "final Ayatana active status");
            }
            catch (Exception error) { failure = error; }
            finally { g_main_loop_quit(loop); }
        });
        try
        {
            g_main_loop_run(loop);
            exercise.GetAwaiter().GetResult();
        }
        finally
        {
            LinuxTrayNative.app_indicator_set_status(indicator, 0);
            LinuxNative.g_object_unref(indicator);
            LinuxNative.gtk_widget_destroy(menu); LinuxNative.g_object_unref(menu);
            g_main_loop_unref(loop);
            panel.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
        Console.WriteLine("PASS: direct GTK/Ayatana owned watcher recovery baseline");
    }
    private static unsafe Task OnUi(Action action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var root = GCHandle.Alloc((action, completion));
        g_idle_add_full(0, (nint)(delegate* unmanaged[Cdecl]<nint, int>)&RunOnUi, GCHandle.ToIntPtr(root), 0);
        return completion.Task;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int RunOnUi(nint data)
    {
        var root = GCHandle.FromIntPtr(data);
        var (action, completion) = ((Action, TaskCompletionSource))root.Target!;
        try { action(); completion.TrySetResult(); }
        catch (Exception error) { completion.TrySetException(error); }
        finally { root.Free(); }
        return 0;
    }
    [LibraryImport("libgtk-3.so.0")] private static partial int gtk_init_check(nint argc, nint argv);
    [LibraryImport("libglib-2.0.so.0")] private static partial nint g_main_loop_new(nint context, int running);
    [LibraryImport("libglib-2.0.so.0")] private static partial void g_main_loop_run(nint loop);
    [LibraryImport("libglib-2.0.so.0")] private static partial void g_main_loop_quit(nint loop);
    [LibraryImport("libglib-2.0.so.0")] private static partial void g_main_loop_unref(nint loop);
    [LibraryImport("libglib-2.0.so.0")] private static partial uint g_idle_add_full(int priority, nint function, nint data, nint notify);
}
