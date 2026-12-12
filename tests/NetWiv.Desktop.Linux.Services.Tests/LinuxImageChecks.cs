using System.Runtime.ExceptionServices;
using NetWiv.Desktop;
using NetWiv.Desktop.Linux;
using NetWiv.Desktop.Services;

internal static class LinuxImageChecks
{
    internal static void Run()
    {
        var backend = new LinuxDesktopBackend();
        var builder = DesktopApplication.CreateBuilder(backend); builder.ExitOnLastWindowClose = false;
        using var app = builder.Build();
        Exception? failure = null; var checks = 0;
        app.Run(async session =>
        {
            try
            {
                await session.Dispatcher.InvokeAsync(() =>
                {
                    using var services = new LinuxDesktopServices(session.Dispatcher);
                    ImageDecodeChecks.Run(services, (value, message) =>
                    {
                        if (!value) throw new InvalidOperationException(message);
                        checks++; Console.WriteLine("PASS: " + message);
                    });
                    return true;
                });
            }
            catch (Exception error) { failure = error; }
            finally { await session.StopAsync(); }
        });
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
        if (checks == 0 || !backend.IsNativeStateReleased) throw new InvalidOperationException("Image checks did not complete native teardown.");
        Console.WriteLine($"PASS {checks}: Linux native PNG/ICO image decoding (no clipboard or desktop interaction)");
    }
}
