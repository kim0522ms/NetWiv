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
        await FinishResultAsync(request, value, error).ConfigureAwait(false);
    }

    private async ValueTask StartUploadAsync(Request request)
    {
        if (!request.Upload!.Activate()) throw new OperationCanceledException();
        await SendAsync(request.Epoch, UploadControl(request, null)).ConfigureAwait(false);
        ValidateRequest(request);
    }

    private async ValueTask UploadConsumedAsync(Request request, long sequence)
    {
        lock (gate)
        {
            if (epoch != request.Epoch || !pending.TryGetValue(request.Id, out var current) || !ReferenceEquals(current, request)
                || request.Token.IsCancellationRequested) return;
        }
        await SendAsync(request.Epoch, UploadControl(request, sequence)).ConfigureAwait(false);
    }

    private static string UploadControl(Request request, long? sequence)
        => sequence is null
            ? "{\"type\":\"upload-ready\",\"version\":1," + request.JsonIdentity + ",\"credits\":1}"
            : string.Create(CultureInfo.InvariantCulture,
                $"{{\"type\":\"upload-credit\",\"version\":1,{request.JsonIdentity},\"sequence\":\"{sequence.Value}\"}}");
}
