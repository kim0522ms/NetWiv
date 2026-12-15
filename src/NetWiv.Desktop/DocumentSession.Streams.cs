using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace NetWiv.Desktop;

internal sealed partial class DocumentSession
{
    private const int BinaryChunkBytes = 48 * 1024;

    internal Action? CreditBlocked { get; set; }
    internal int WaitingForStreamCredit
    {
        get { lock (gate) return pending.Values.Count(request => request.Credit?.IsWaiting == true); }
    }

    private async Task ExecuteStreamAsync(Request request, EndpointRegistry.Endpoint endpoint, JsonElement args, Uri origin)
    {
        lock (gate)
        {
            if (epoch != request.Epoch || !pending.TryGetValue(request.Id, out var current) || !ReferenceEquals(current, request))
            {
                request.Dispose();
                return;
            }
        }
        string? error = null;
        var credit = request.Credit!;
        var context = CreateContext(request, origin);
        using var execution = UiExecutionContext.Enter(new UiExecutionLease(() => IsCurrent(request.Epoch), request.DocumentLifetime));
        try
        {
            request.Token.ThrowIfCancellationRequested();
            args = await permissions.ApplyRequestPolicyAsync(request.EndpointId, args, context, request.Token, endpoint.Limits.RequestBytes).ConfigureAwait(false);
            ValidateRequest(request);
            if (request.Upload is not null) await StartUploadAsync(request).ConfigureAwait(false);
            await using var lifetime = new ResponseLifetime();
            context = context with { ResponseLifetime = lifetime };
            if (endpoint.Binary is { } binary)
            {
                var body = await binary(args, request.Upload, context, request.Token).ConfigureAwait(false);
                await using var owned = ReferenceEquals(body, request.Upload) ? null : body;
                using var delivery = new BinaryDeliveryBuffer(request.DeliveryPrefix + request.StreamPrefix, request.DocumentNonce, request.DocumentLifetime,
                    request.Epoch, request.Id, request.Token, request.BinaryBytes);
                byte[]? buffer = null;
                try
                {
                    while (true)
                    {
                        await credit.TakeAsync(request.Token).ConfigureAwait(false);
                        if (buffer is null)
                        {
                            buffer = ArrayPool<byte>.Shared.Rent(BinaryChunkBytes);
                            // The application stream must never see data from a previous renter.
                            buffer.AsSpan().Clear();
                        }
                        var chunk = buffer.AsMemory(0, BinaryChunkBytes);
                        var count = await body.ReadAsync(chunk, request.Token).ConfigureAwait(false);
                        request.Token.ThrowIfCancellationRequested();
                        if (count == 0) break;
                        var sequence = credit.Produced();
                        await SendBinaryAsync(request, delivery, sequence, chunk[..count]).ConfigureAwait(false);
                    }
                }
                finally
                {
                    // Both producer reads and native borrows must finish before the rental can be reused.
                    if (buffer is not null) ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
                }
            }
            else
            {
                await using var iterator = endpoint.Items!(args, request.Upload, context, request.Token).GetAsyncEnumerator(request.Token);
                while (true)
                {
                    await credit.TakeAsync(request.Token).ConfigureAwait(false);
                    if (!await iterator.MoveNextAsync().ConfigureAwait(false)) break;
                    var sequence = credit.Produced();
                    var prefix = string.Create(CultureInfo.InvariantCulture, $"{request.StreamPrefix}{sequence}\",\"value\":");
                    await SendJsonAsync(request, prefix, iterator.Current).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested || credit.IsRevoked) { error = "cancelled"; }
        catch (JsonException) { error = "invalid_arguments"; }
        catch (EndpointRequestDeniedException) { error = "permission_denied"; }
        catch (PayloadTooLargeException) { error = "message_too_large"; }
        catch { error = "endpoint_failed"; }
        bool deliver;
        long total;
        lock (gate)
        {
            error = request.Failure ?? error;
            total = credit.Count;
            deliver = epoch == request.Epoch && RemovePending(request);
        }
        request.Dispose();
        if (deliver) await SendAsync(request.Epoch, StreamEnd(request.Id, request.Epoch, total, error)).ConfigureAwait(false);
    }

    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask SendBinaryAsync(Request request, BinaryDeliveryBuffer delivery, long sequence, ReadOnlyMemory<byte> bytes)
    {
        lock (gate) { if (epoch != request.Epoch || documentNonce != request.DocumentNonce) return; }
        try { await window.DeliverBinaryAsync(request.Epoch, request.DocumentNonce, delivery, sequence, bytes).ConfigureAwait(false); }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested || request.Credit!.IsRevoked) { throw; }
        catch (OperationCanceledException) when (!IsCurrentDocument(request.Epoch, request.DocumentNonce)) { }
        catch (Exception error) { window.FailIfRunning(error); }
    }

    private static string StreamEnd(string id, string epoch, long sequence, string? error)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteStreamHeader(writer, "stream-end", id, epoch, sequence);
            writer.WriteBoolean("ok", error is null);
            if (error is not null)
            {
                writer.WriteStartObject("error");
                writer.WriteString("code", error);
                writer.WriteString("message", "The document stream ended with an error.");
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteStreamHeader(Utf8JsonWriter writer, string type, string id, string epoch, long sequence)
    {
        writer.WriteStartObject();
        writer.WriteString("type", type);
        writer.WriteNumber("version", 1);
        writer.WriteString("id", id);
        writer.WriteString("epoch", epoch);
        writer.WriteString("sequence", sequence.ToString(CultureInfo.InvariantCulture));
    }
}
