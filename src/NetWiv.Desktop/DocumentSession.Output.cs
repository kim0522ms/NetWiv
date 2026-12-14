using System.Text.Encodings.Web;

namespace NetWiv.Desktop;

internal sealed partial class DocumentSession
{
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask FinishResultAsync(Request request, SerializedJson? value, string? error)
    {
        // Free the ID at completion, but account for queued replies until the renderer
        // has copied them. A slow document must not accumulate an unbounded writer queue.
        int size = value?.Utf8.Length ?? 0;
        bool deliver;
        lock (gate)
        {
            error = request.Failure ?? error;
            deliver = epoch == request.Epoch && RemovePending(request);
            if (deliver) { sendingResults++; queuedBytes += size; }
        }
        request.Dispose();
        if (!deliver) { value?.Dispose(); return; }
        void ReleaseSlot()
        {
            lock (gate)
            {
                if (epoch == request.Epoch) { sendingResults--; queuedBytes -= size; }
            }
        }
        // Completion on a worker thread can lag the renderer by hundreds of requests.
        // A native receipt and this fallback share one release, including on failure.
        value?.OnDelivered(ReleaseSlot);
        try { await SendResultAsync(request, value, error).ConfigureAwait(false); }
        finally
        {
            if (value is null) ReleaseSlot();
            else value.Delivered();
        }
    }

    private Task SendResultAsync(Request request, SerializedJson? value, string? error)
    {
        if (error is not null || value is null)
        {
            value?.Dispose();
            var script = request.DeliveryPrefix + Result(request.Id, request.Epoch, null, error) + ");}";
            return SendScriptAsync(request.Epoch, request.DocumentNonce, script);
        }
        // Epoch is a framework-generated GUID; only the document-provided ID needs escaping.
        var prefix = $$"""{"type":"result","version":1,"id":"{{JavaScriptEncoder.Default.Encode(request.Id)}}","epoch":"{{request.Epoch}}","ok":true,"value":""";
        return SendJsonAsync(request, prefix, value);
    }

    private async Task SendJsonAsync(Request request, string prefix, SerializedJson value)
    {
        using (value)
        {
            if (!IsCurrentDocument(request.Epoch, request.DocumentNonce)) return;
            var delivery = new JsonDelivery(request.DeliveryPrefix, prefix, value);
            try { await window.DeliverJsonAsync(request.Epoch, request.DocumentNonce, delivery).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!IsCurrentDocument(request.Epoch, request.DocumentNonce)) { }
            catch (Exception failure) { window.FailIfRunning(failure); }
        }
    }
}
