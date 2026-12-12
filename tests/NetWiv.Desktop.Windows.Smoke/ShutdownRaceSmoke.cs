using System.Text;
using NetWiv.Desktop;
using NetWiv.Desktop.Windows;

internal static partial class Program
{
    private static void RunAcknowledgementStopRace()
    {
        for (int iteration = 0; iteration < 3; iteration++)
        {
            var backend = new WindowsDesktopBackend();
            var builder = DesktopApplication.CreateBuilder(backend);
            var acknowledged = Signal();
            var resourceStarted = Signal();
            var resourceReleased = Signal();
            var resourceReturned = Signal();
            var stopping = Signal();
            var releaseStop = Signal();
            builder.Lifecycles.Add(new HeldStop(stopping, releaseStop));
            builder.Endpoints.Add("ack", SmokeJson.Default.String, SmokeJson.Default.String, async (value, _, _) =>
            {
                acknowledged.TrySetResult(); // The host can begin shutdown before the result is delivered.
                await Task.Yield();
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
                                resourceReturned.TrySetResult();
                                return new ResourceResponse(200, "text/plain", Encoding.UTF8.GetBytes("late native response"));
                            }
                            const string html = "<!doctype html><script type=module>import {connectDesktopClient,defineEndpoint} from '/netwiv-desktop.js'; const client=await connectDesktopClient(); void fetch('/pending-resource'); void client.invoke(defineEndpoint('ack'),'acknowledged').catch(()=>{});</script>";
                            return new ResourceResponse(200, "text/html", Encoding.UTF8.GetBytes(html));
                        }
                    });
                    await acknowledged.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    await resourceStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    Task stop = session.StopAsync().AsTask();
                    await stopping.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    // Keep the native host alive while ordinary admission is closed, then
                    // finish a resource deferral. Its native continuation must remain admissible.
                    resourceReleased.TrySetResult();
                    await resourceReturned.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    await Task.Delay(50);
                    await session.Dispatcher.InvokeSystemAsync(() => true);
                    releaseStop.TrySetResult();
                    await stop;
                }
                finally { resourceReleased.TrySetResult(); releaseStop.TrySetResult(); await session.StopAsync(); }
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
