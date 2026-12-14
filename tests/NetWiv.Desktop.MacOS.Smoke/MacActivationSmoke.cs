using NetWiv.Desktop;
using NetWiv.Desktop.MacOS;

internal static class MacActivationSmoke
{
    internal static int Run()
    {
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend = new MacOSDesktopBackend();
        var builder = DesktopApplication.CreateBuilder(backend);
        builder.Lifecycles.Add(new DelayedActivationLifecycle(backend, received));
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

    private sealed class DelayedActivationLifecycle(MacOSDesktopBackend backend, TaskCompletionSource received) : IDesktopLifecycle
    {
        private Action<IReadOnlyList<Uri>>? handler;
        public async ValueTask StartAsync(DesktopSession session, CancellationToken token)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromMinutes(1));
            var expected = new[] { new Uri("netwiv-synthetic://first/"), new Uri("netwiv-synthetic://second/") };
            while (await backend.Dispatcher.InvokeAsync(() => backend.ReceivedOpenUrlCount) < expected.Length)
                await Task.Delay(20, deadline.Token);
            // Launch Services may deliver one event per URL even for a single open request.
            int next = 0;
            handler = urls =>
            {
                foreach (var url in urls)
                    if (next >= expected.Length || url != expected[next++])
                        throw new InvalidOperationException("Unexpected or out-of-order startup URL.");
                if (next == expected.Length) received.TrySetResult();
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
