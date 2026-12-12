using NetWiv.Desktop;
using NetWiv.Desktop.MacOS;

internal static class MacActivationSmoke
{
    internal static int Run()
    {
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = DesktopApplication.CreateBuilder(new MacOSDesktopBackend());
        builder.Lifecycles.Add(new DelayedActivationLifecycle(received));
        using var app = builder.Build();
        Exception? failure = null;
        var completed = 0;
        app.Run(async session =>
        {
            await session.CreateWindowAsync(new WindowOptions { Title = "Synthetic startup activation" },
                new WebViewOptions { ResourceHandler = (_, _) => ValueTask.FromResult(new ResourceResponse(200, "text/html", "<!doctype html><p>Synthetic activation</p>"u8.ToArray())) });
            _ = FinishAsync(session);
        });
        if (failure is { } error) throw new InvalidOperationException("The synthetic startup activation fixture failed.", error);
        if (Volatile.Read(ref completed) == 0) throw new InvalidOperationException("Startup activation was not delivered.");
        Console.WriteLine("PASS: native URL activation survived delayed startup handler registration in order.");
        return 0;

        async Task FinishAsync(DesktopSession session)
        {
            try
            {
                await received.Task.WaitAsync(TimeSpan.FromSeconds(15));
                Interlocked.Exchange(ref completed, 1);
            }
            catch (Exception error) { Interlocked.CompareExchange(ref failure, error, null); }
            finally { await session.StopAsync(); }
        }
    }

    private sealed class DelayedActivationLifecycle(TaskCompletionSource received) : IDesktopLifecycle
    {
        private Action<IReadOnlyList<Uri>>? handler;
        public async ValueTask StartAsync(DesktopSession session, CancellationToken token)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), token);
            handler = urls =>
            {
                if (urls.Count == 2 && urls[0] == new Uri("netwiv-synthetic://first/") && urls[1] == new Uri("netwiv-synthetic://second/"))
                    received.TrySetResult();
                else received.TrySetException(new InvalidOperationException("The synthetic activation URL batch changed or lost order."));
            };
            session.OpenedUrls += handler;
        }
        public ValueTask StopAsync(DesktopSession session, CancellationToken token)
        {
            if (handler is not null) session.OpenedUrls -= handler;
            return ValueTask.CompletedTask;
        }
    }
}
