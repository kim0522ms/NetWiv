using System.Text;
using NetWiv.Desktop;
using NetWiv.Desktop.Windows;

internal static partial class Program
{
    private static void RunStartupFailureAfterStop()
    {
        // Startup resumes from StopAsync while the native loop ends, sometimes on either side of its last message.
        for (int iteration = 0; iteration < 40; iteration++)
        {
            var builder = DesktopApplication.CreateBuilder(new WindowsDesktopBackend());
            builder.ExitOnLastWindowClose = false;
            using DesktopApplication app = builder.Build();
            var expected = new InvalidOperationException("synthetic startup failure");
            Exception? reported = null;
            try { app.Run(async session => { try { throw expected; } finally { await session.StopAsync(); } }); }
            catch (InvalidOperationException error) { reported = error.InnerException; }
            if (!ReferenceEquals(reported, expected)) throw new InvalidOperationException("A native run lost the failure of its startup callback.");
        }
    }

    private static void RunAcknowledgementStopRace()
    {
        for (int iteration = 0; iteration < 3; iteration++)
        {
            var backend = new WindowsDesktopBackend();
            var builder = DesktopApplication.CreateBuilder(backend);
            var acknowledged = Signal();
            var resourceStarted = Signal();
            var resourceReleased = Signal();
            var resourceDisposed = Signal();
            var stopping = Signal();
            var releaseStop = Signal();
            builder.Lifecycles.Add(new HeldStop(stopping, releaseStop));
            builder.Endpoints.Add("ack", SmokeJson.Default.String, SmokeJson.Default.String, async (value, _, _) =>
            {
                acknowledged.TrySetResult(); // The host can begin shutdown before the result is delivered.
                await stopping.Task;
                return value;
            });
            builder.Permissions.AllowLocal("ack");
            using DesktopApplication app = builder.Build();
            app.Run(async session =>
            {
                try
                {
                    await session.CreateWindowAsync(new WindowOptions { Id = "ack-stop", Visible = false }, new WebViewOptions
                    {
                        ResourceHandler = async (request, _) =>
                        {
                            if (FrontendAssets.TryGetValue(request.Uri.AbsolutePath, out byte[]? script)) return new ResourceResponse(200, "text/javascript", script);
                            if (request.Uri.AbsolutePath == "/pending-resource")
                            {
                                resourceStarted.TrySetResult();
                                await resourceReleased.Task.ConfigureAwait(false);
                                var body = new SmokeReadStream("late native response"u8.ToArray(), () => resourceDisposed.TrySetResult());
                                return ResourceResponse.FromStream(200, "text/plain", body, body.Length);
                            }
                            const string html = "<!doctype html><script type=module>import {connectDesktopClient,defineEndpoint} from '/netwiv-desktop.js'; const client=await connectDesktopClient(); void fetch('/pending-resource'); void client.invoke(defineEndpoint('ack'),'acknowledged').catch(()=>{});</script>";
                            return new ResourceResponse(200, "text/html", Encoding.UTF8.GetBytes(html));
                        }
                    });
                    using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(1));
                    async Task WaitFor(Task signal, string stage)
                    {
                        try { await signal.WaitAsync(deadline.Token); }
                        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
                        { throw new TimeoutException($"Shutdown iteration {iteration}: waiting for {stage}."); }
                    }
                    await WaitFor(resourceStarted.Task, "pending resource");
                    await WaitFor(acknowledged.Task, "endpoint acknowledgement");
                    Task stop = session.StopAsync().AsTask();
                    await WaitFor(stopping.Task, "lifecycle stop");
                    // Keep the native host alive while ordinary admission is closed, then
                    // finish a resource deferral. Its native continuation must remain admissible.
                    resourceReleased.TrySetResult();
                    // ResolveResourceAsync releases an untransferred stream after completing the native deferral.
                    await WaitFor(resourceDisposed.Task, "deferred response disposal");
                    releaseStop.TrySetResult();
                    await stop;
                }
                finally { stopping.TrySetResult(); resourceReleased.TrySetResult(); releaseStop.TrySetResult(); await session.StopAsync(); }
            });
        }
    }

    private sealed class HeldStop(TaskCompletionSource stopping, TaskCompletionSource release) : IDesktopLifecycle
    {
        public ValueTask StartAsync(DesktopSession session, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public async ValueTask StopAsync(DesktopSession session, CancellationToken cancellationToken)
        { stopping.TrySetResult(); await release.Task.ConfigureAwait(false); }
    }
}
