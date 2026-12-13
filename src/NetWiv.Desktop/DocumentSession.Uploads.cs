using System.Globalization;
using System.Text.Json;

namespace NetWiv.Desktop;

internal sealed partial class DocumentSession
{
    private async Task ExecuteUploadAsync(Request request, EndpointRegistry.Endpoint endpoint, JsonElement args, Uri origin)
    {
        lock (gate)
        {
            if (epoch != request.Epoch || !pending.TryGetValue(request.Id, out var current) || !ReferenceEquals(current, request))
            {
                request.Dispose();
                return;
            }
        }
        SerializedJson? value = null;
        string? error = null;
        using var execution = UiExecutionContext.Enter(new UiExecutionLease(() => IsCurrent(request.Epoch), request.DocumentLifetime));
        try
        {
            request.Token.ThrowIfCancellationRequested();
            var context = CreateContext(request, origin);
            args = await permissions.ApplyRequestPolicyAsync(request.EndpointId, args, context, request.Token, endpoint.Limits.RequestBytes).ConfigureAwait(false);
            ValidateRequest(request);
            await StartUploadAsync(request).ConfigureAwait(false);
            value = await endpoint.Upload!(args, request.Upload!, context, request.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.CancellationRequested) { error = "cancelled"; }
        catch (JsonException) { error = "invalid_arguments"; }
        catch (EndpointRequestDeniedException) { error = "permission_denied"; }
        catch (PayloadTooLargeException) { error = "message_too_large"; }
        catch { error = "endpoint_failed"; }
        bool deliver;
        lock (gate)
        {
            error = request.Failure ?? error;
            deliver = epoch == request.Epoch && pending.TryGetValue(request.Id, out var current) && ReferenceEquals(current, request);
            if (deliver) pending.Remove(request.Id);
        }
        request.Dispose();
        if (deliver) await SendResultAsync(request, value, error).ConfigureAwait(false);
        else value?.Dispose();
    }

    private async ValueTask StartUploadAsync(Request request)
    {
        if (!request.Upload!.Activate()) throw new OperationCanceledException();
        await SendAsync(request.Epoch, UploadControl("upload-ready", request, null)).ConfigureAwait(false);
        ValidateRequest(request);
    }

    private async ValueTask UploadConsumedAsync(Request request, long sequence)
    {
        lock (gate)
        {
            if (epoch != request.Epoch || !pending.TryGetValue(request.Id, out var current) || !ReferenceEquals(current, request)
                || request.Token.IsCancellationRequested) return;
        }
        await SendAsync(request.Epoch, UploadControl("upload-credit", request, sequence)).ConfigureAwait(false);
    }

    private static string UploadControl(string type, Request request, long? sequence)
        => "{\"type\":" + Quote(type) + ",\"version\":1,\"id\":" + Quote(request.Id) + ",\"epoch\":" + Quote(request.Epoch)
            + (sequence is null ? ",\"credits\":1}" : ",\"sequence\":" + Quote(sequence.Value.ToString(CultureInfo.InvariantCulture)) + "}");
}
