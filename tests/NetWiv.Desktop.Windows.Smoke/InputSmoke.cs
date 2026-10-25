using System.Text;
using System.Threading.Channels;
using NetWiv.Desktop;
using NetWiv.Desktop.Windows;

internal static partial class Program
{
    private static void RunInputScenario()
    {
        var reports = Channel.CreateUnbounded<string>();
        var focus = Channel.CreateUnbounded<(string View, bool Focused)>();
        var builder = DesktopApplication.CreateBuilder(new WindowsDesktopBackend());
        builder.Endpoints.Add("input-report", SmokeJson.Default.String, SmokeJson.Default.String, (value, _, _) =>
        { reports.Writer.TryWrite(value); return ValueTask.FromResult(value); });
        builder.Permissions.AllowLocal("input-report");
        using DesktopApplication app = builder.Build();
        Task startupTask = Task.CompletedTask;
        try { app.Run(session => new ValueTask(startupTask = Exercise(session))); }
        finally { startupTask.GetAwaiter().GetResult(); }

        async Task Exercise(DesktopSession session)
        {
            try
            {
                DesktopWindow main = await session.CreateWindowAsync(new WindowOptions { Id = "input", Width = 700, Height = 500 }, InputOptions("main"));
                await ReadInputReport(reports.Reader, "main:ready");
                DesktopWebView first = await main.CreateWebViewAsync("input-first", InputOptions("first", ExternalDropMode.Disabled), new LogicalRect(10, 10, 300, 200));
                await ReadInputReport(reports.Reader, "first:ready");
                DesktopWebView second = await main.CreateWebViewAsync("input-second", InputOptions("second"), new LogicalRect(330, 10, 300, 200));
                await ReadInputReport(reports.Reader, "second:ready");
                main.WebView.FocusChanged += change => focus.Writer.TryWrite(("main", change.Focused));
                first.FocusChanged += change => focus.Writer.TryWrite(("first", change.Focused));
                second.FocusChanged += change => focus.Writer.TryWrite(("second", change.Focused));
                const WebViewInputCapabilities required = WebViewInputCapabilities.Focus | WebViewInputCapabilities.FocusTraversal
                    | WebViewInputCapabilities.FocusEvents | WebViewInputCapabilities.DisableExternalDrop;
                foreach (DesktopWebView view in new[] { main.WebView, first, second })
                {
                    WebViewInputCapabilities capabilities = await view.GetInputCapabilitiesAsync();
                    if ((capabilities & required) != required || capabilities.HasFlag(WebViewInputCapabilities.NativeFileDrop))
                        throw new InvalidOperationException("WebView input capabilities did not describe the windowed engine.");
                    await view.SetExternalDropModeAsync(ExternalDropMode.Disabled);
                    await view.SetExternalDropModeAsync(ExternalDropMode.Browser);
                    try { await view.SetExternalDropModeAsync(ExternalDropMode.NativeFiles); throw new InvalidOperationException("Native file dragging was silently accepted."); }
                    catch (NotSupportedException) { }
                }
                nint mainHandle = ((INativeWindowHandle)main.Host).Handle;
                await NativeDragFixture.OnSourceThread(() => NativeDragFixture.ActivateOwnedWindow(mainHandle));
                await main.FocusAsync();
                // Establish a known active view before checking causal native transitions.
                await main.WebView.FocusAsync(WebViewFocusDirection.Next);
                await main.WebView.EvaluateAsync(InputReportScript("main"));
                await ReadInputReport(reports.Reader, "main:first:true");
                while (focus.Reader.TryRead(out _)) { }
                await first.FocusAsync(WebViewFocusDirection.Next);
                await ReadFocusTransition(focus.Reader, "main", "first");
                await first.EvaluateAsync(InputReportScript("first"));
                await ReadInputReport(reports.Reader, "first:first:true");
                await second.FocusAsync(WebViewFocusDirection.Previous);
                await ReadFocusTransition(focus.Reader, "first", "second");
                await second.EvaluateAsync(InputReportScript("second"));
                await ReadInputReport(reports.Reader, "second:last:true");
                await main.WebView.FocusAsync();
                await ReadFocusTransition(focus.Reader, "second", "main");
                await first.SetExternalDropModeAsync(ExternalDropMode.Disabled);
                await first.CloseAsync();
                await second.FocusAsync(WebViewFocusDirection.Next);
                await ReadFocusTransition(focus.Reader, "main", "second");
                await main.CloseAsync();
                if (!first.IsClosed || !second.IsClosed) throw new InvalidOperationException("Input subscriptions outlived their parent.");
            }
            finally { await session.StopAsync(); }
        }
    }

    private static WebViewOptions InputOptions(string name, ExternalDropMode mode = ExternalDropMode.Browser) => new()
    {
        ExternalDrop = mode,
        ResourceHandler = (request, _) =>
        {
            if (FrontendAssets.TryGetValue(request.Uri.AbsolutePath, out byte[]? module))
                return ValueTask.FromResult(new ResourceResponse(200, "text/javascript", module));
            string html = "<!doctype html><title>Owned input fixture</title><input id=first><input id=last><script type=module>"
                + "import {connectDesktopClient,defineEndpoint} from '/netwiv-desktop.js'; const client=await connectDesktopClient();"
                + "await client.invoke(defineEndpoint('input-report'),'" + name + ":ready');</script>";
            return ValueTask.FromResult(new ResourceResponse(200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(html)));
        }
    };

    private static string InputReportScript(string name) => "void(async()=>{const {connectDesktopClient,defineEndpoint}=await import('/netwiv-desktop.js');"
        + "const client=await connectDesktopClient();await client.invoke(defineEndpoint('input-report'),'" + name
        + ":'+document.activeElement.id+':'+document.hasFocus());})();";

    private static async Task ReadInputReport(ChannelReader<string> reports, string expected)
    {
        string actual;
        try { actual = await reports.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15)); }
        catch (TimeoutException) { throw new TimeoutException("Timed out waiting for input assertion: " + expected); }
        if (actual != expected) throw new InvalidOperationException("Input guest assertion: " + actual + " (expected " + expected + ")");
    }

    private static async Task ReadFocusTransition(ChannelReader<(string View, bool Focused)> focus, string previous, string next)
    {
        // Different controllers deliver their native notifications asynchronously; there
        // is no cross-controller LostFocus-before-GotFocus guarantee. Preserve both.
        var expected = new HashSet<(string, bool)> { (previous, false), (next, true) };
        for (int index = 0; index < 2; index++)
        {
            (string actualView, bool actualFocused) = await focus.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            if (!expected.Remove((actualView, actualFocused)))
                throw new InvalidOperationException("Unexpected native focus event: " + actualView + ":" + actualFocused);
        }
    }
}
