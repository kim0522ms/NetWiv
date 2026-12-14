using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NetWiv.Desktop;
using NetWiv.Desktop.Linux;

internal static partial class DispatcherPressureChecks
{
    internal static void Run()
    {
        var backend = new LinuxDesktopBackend();
        var builder = DesktopApplication.CreateBuilder(backend);
        builder.ExitOnLastWindowClose = false;
        using var application = builder.Build();
        Task? work = null;
        application.Run(session => { work = CheckAsync(session); return new ValueTask(work); });
        (work ?? throw new InvalidOperationException("The pressure fixture did not start.")).GetAwaiter().GetResult();
        if (!backend.IsNativeStateReleased) throw new InvalidOperationException("The pressure fixture retained backend native owners.");
        Console.WriteLine("PASS: native GTK paints while bounded dispatcher pressure remains active");
    }

    private static async Task CheckAsync(DesktopSession session)
    {
        var fixture = new PaintWindow(session.Dispatcher);
        try
        {
            await session.Dispatcher.InvokeAsync(() => { fixture.Initialize(); return true; });
            await fixture.FirstPaint.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var pressure = await session.Dispatcher.InvokeAsync(fixture.StartPressure);
            var result = await pressure.WaitAsync(TimeSpan.FromSeconds(30));
            Console.WriteLine($"GTK pressure: work={result.Work}, in-pressure draws={result.Draws}, last draw={result.LastDrawMilliseconds:F0}ms, elapsed={result.Milliseconds:F0}ms");
            if (result.Work < 64 || result.Draws < 2)
                throw new InvalidOperationException("GTK did not sustain painting before dispatcher pressure ended.");
        }
        finally
        {
            await session.Dispatcher.InvokeAsync(() => { fixture.Dispose(); return true; });
            await session.StopAsync();
        }
        if (!fixture.IsReleased) throw new InvalidOperationException("The native draw signal or root was retained.");
    }

    private sealed class PaintWindow(IUiDispatcher dispatcher) : IDisposable
    {
        private nint window, root;
        private ulong signal;
        private bool active;
        private long started, work, draws, lastDraw, lastDrawWork;
        private readonly TaskCompletionSource<Result> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource FirstPaint { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool IsReleased => window == 0 && root == 0 && signal == 0;

        internal unsafe void Initialize()
        {
            window = Native.gtk_window_new(0);
            Native.g_object_ref_sink(window);
            Native.gtk_window_set_title(window, "Synthetic dispatcher pressure");
            Native.gtk_window_set_default_size(window, 240, 160);
            root = GCHandle.ToIntPtr(GCHandle.Alloc(this));
            signal = Native.g_signal_connect_data(window, "draw",
                (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, int>)&OnDraw, root, 0, 0);
            Native.gtk_widget_show_all(window);
            gtk_widget_queue_draw(window);
        }

        internal Task<Result> StartPressure()
        {
            active = true;
            started = Stopwatch.GetTimestamp();
            dispatcher.Post(Step);
            return completion.Task;
        }

        private void Step()
        {
            if (!active) return;
            var elapsed = Stopwatch.GetElapsedTime(started);
            if (draws >= 2)
            {
                active = false;
                completion.TrySetResult(new(work, draws, elapsed.TotalMilliseconds,
                    lastDraw == 0 ? 0 : Stopwatch.GetElapsedTime(started, lastDraw).TotalMilliseconds));
                return;
            }
            work++;
            if ((work & 63) == 0) gtk_widget_queue_draw(window);
            dispatcher.Post(Step);
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int OnDraw(nint widget, nint cairo, nint data)
        {
            using var scope = UiExecutionContext.Suppress();
            var owner = (PaintWindow)GCHandle.FromIntPtr(data).Target!;
            owner.FirstPaint.TrySetResult();
            if (owner.active && owner.work >= 64 && owner.work > owner.lastDrawWork)
            {
                owner.draws++;
                owner.lastDrawWork = owner.work;
                owner.lastDraw = Stopwatch.GetTimestamp();
            }
            return 0;
        }

        public void Dispose()
        {
            active = false;
            if (signal != 0) { Native.g_signal_handler_disconnect(window, signal); signal = 0; }
            if (window != 0) { Native.gtk_widget_destroy(window); Native.g_object_unref(window); window = 0; }
            if (root != 0) { GCHandle.FromIntPtr(root).Free(); root = 0; }
        }
    }

    private sealed record Result(long Work, long Draws, double Milliseconds, double LastDrawMilliseconds);
    [LibraryImport("libgtk-3.so.0")] private static partial void gtk_widget_queue_draw(nint widget);
}
