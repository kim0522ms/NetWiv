using NetWiv.Desktop;
using NetWiv.Desktop.Windows;

internal static partial class Program
{
    private static void RunDevToolsPolicyScenario()
    {
        var backend = new WindowsDesktopBackend();
        var builder = DesktopApplication.CreateBuilder(backend);
        builder.ExitOnLastWindowClose = false;
        using var app = builder.Build();
        Task work = Task.CompletedTask;
        try { app.Run(session => new ValueTask(work = Exercise(session))); }
        finally { work.GetAwaiter().GetResult(); }

        async Task Exercise(DesktopSession session)
        {
            try
            {
                var disabled = await session.CreateWindowAsync(new() { Id = "devtools-disabled", Visible = false, InitiallyFocused = false }, Options(false));
                var enabled = await session.CreateWindowAsync(new() { Id = "devtools-enabled", Visible = false, InitiallyFocused = false }, Options(true));
                var disabledChild = await enabled.CreateWebViewAsync("devtools-disabled-child", Options(false), new(0, 0, 240, 180));
                var enabledChild = await disabled.CreateWebViewAsync("devtools-enabled-child", Options(true), new(0, 0, 240, 180));
                foreach (var view in new[] { disabled.WebView, disabledChild })
                {
                    bool rejected = false;
                    try { await view.SetDevToolsAsync(true); }
                    catch (NotSupportedException) { rejected = true; }
                    if (!rejected) throw new InvalidOperationException("A disabled Windows WebView admitted developer tools.");
                    if ((await view.GetCapabilitiesAsync()).HasFlag(WebViewCapabilities.DevTools))
                        throw new InvalidOperationException("A disabled Windows WebView advertised developer tools.");
                    rejected = false;
                    try { await ((IWebViewFeaturesHost)view.Host).SetDevToolsAsync(true); }
                    catch (NotSupportedException) { rejected = true; }
                    if (!rejected) throw new InvalidOperationException("A raw disabled Windows host admitted developer tools.");
                    if ((await view.GetSnapshotAsync()).DevToolsOpen is not null)
                        throw new InvalidOperationException("Windows substituted a cached developer-tools state.");
                }
                foreach (var view in new[] { enabled.WebView, enabledChild })
                {
                    var capabilities = await view.GetCapabilitiesAsync();
                    if (!capabilities.HasFlag(WebViewCapabilities.DevTools) || capabilities.HasFlag(WebViewCapabilities.CloseDevTools))
                        throw new InvalidOperationException("Windows developer-tools capabilities did not match per-view policy and native limits.");
                    await view.SetDevToolsAsync(true);
                    if ((await view.GetSnapshotAsync()).DevToolsOpen is not null)
                        throw new InvalidOperationException("A successful open request was treated as a Windows developer-tools state query.");
                    bool rejected = false;
                    try { await view.SetDevToolsAsync(false); }
                    catch (NotSupportedException) { rejected = true; }
                    if (!rejected || (await view.GetSnapshotAsync()).DevToolsOpen is not null)
                        throw new InvalidOperationException("Unsupported Windows developer-tools close/state was represented as supported.");
                }
                await disabled.CloseAsync(); await enabled.CloseAsync();
                if (!disabledChild.IsClosed || !enabledChild.IsClosed || session.Windows.Count != 0
                    || await session.Dispatcher.InvokeAsync(() => backend.OwnedWindowCount) != 0)
                    throw new InvalidOperationException("Developer-tools policy retained native view owners.");
            }
            finally { await session.StopAsync(); }
        }

        static WebViewOptions Options(bool enabled) => new() { Source = new Uri("about:blank"), DevTools = enabled };
    }
}
