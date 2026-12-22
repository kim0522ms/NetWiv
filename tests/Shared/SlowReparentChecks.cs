using System.Diagnostics;
using System.Text.Json;
using NetWiv.Desktop;

/// <summary>Moves a view whose renderer is busy for longer than any delay that the product may treat as a failure.</summary>
internal static class SlowReparentChecks
{
    internal static async Task RunAsync(DesktopSession session)
    {
        var page = new WebViewOptions
        {
            ResourceHandler = (_, _) => ValueTask.FromResult(new ResourceResponse(200, "text/html", "<!doctype html><title>Slow move</title>"u8.ToArray()))
        };
        var source = await session.CreateWindowAsync(new WindowOptions { Id = "slow-source", Visible = false }, page);
        var destination = await session.CreateWindowAsync(new WindowOptions { Id = "slow-destination", Visible = false }, page);
        var child = await source.CreateWebViewAsync("slow-child", page, new LogicalRect(0, 0, 100, 100));
        await AnswersAsync(child);
        var busy = child.EvaluateAsync("const end=Date.now()+7000;while(Date.now()<end){}").AsTask();
        // Some engines complete the submission and others the script. Only its start matters here.
        await Task.WhenAny(busy, Task.Delay(500));
        await child.ReparentAsync(destination, new LogicalRect(0, 0, 100, 100)).AsTask().Observed();
        if (child.IsClosed || !ReferenceEquals(child.Parent, destination) || !destination.WebViews.Contains(child))
            throw new InvalidOperationException("A busy renderer lost its reparented view.");
        try { await busy.Observed(); }
        catch (OperationCanceledException) { } // The move retired the old document lease.
        await AnswersAsync(child);
        await destination.CloseAsync();
        if (!child.IsClosed) throw new InvalidOperationException("The new owner did not close its moved view.");
        await source.CloseAsync();
    }

    private static async Task AnswersAsync(DesktopWebView view)
    {
        for (var waited = Stopwatch.StartNew(); ;)
        {
            try
            {
                if ((await view.EvaluateScriptAsync("6*7")) is { ValueKind: JsonValueKind.Number } value && value.GetInt32() == 42) return;
            }
            catch (InvalidOperationException) when (!view.IsClosed && waited.Elapsed < Observation.Limit) { } // Not committed yet.
            catch (OperationCanceledException) when (!view.IsClosed && waited.Elapsed < Observation.Limit) { }
            if (waited.Elapsed >= Observation.Limit) throw new TimeoutException("The moved document did not answer: " + view.Id);
            await Task.Delay(25);
        }
    }
}
