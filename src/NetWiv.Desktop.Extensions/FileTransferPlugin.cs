using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace NetWiv.Desktop.Extensions;

public sealed record FileTransferRequest(Uri Destination, string Path, string Method = "POST", Dictionary<string, string>? Headers = null);
public sealed record FileTransferEvent(string Kind, string Transferred, string? Total = null, int Attempt = 1, int? Status = null, Uri? Destination = null);

/// <summary>File bytes stay on native streams. Guests select only an operation path inside a captured scope and an already allowed HTTP origin.</summary>
public sealed class FileTransferPlugin(string id, ScopedHttpClient client, ScopedFileSystem files) : IDesktopPlugin
{
    public string Id { get; } = PluginIds.Validate(id);
    public void Register(DesktopPluginRegistration registration)
    {
        registration.Endpoints.AddStream(Id + ".download", TransferJson.Default.FileTransferRequest, TransferJson.Default.FileTransferEvent,
            (request, context, token) => TransferAsync(request, false, token));
        registration.Endpoints.AddStream(Id + ".upload", TransferJson.Default.FileTransferRequest, TransferJson.Default.FileTransferEvent,
            (request, context, token) => TransferAsync(request, true, token));
    }
    private async IAsyncEnumerable<FileTransferEvent> TransferAsync(FileTransferRequest request, bool upload,
        [EnumeratorCancellation] CancellationToken cancellation)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var events = Channel.CreateBounded<FileTransferEvent>(new BoundedChannelOptions(1) { SingleReader = true, SingleWriter = true });
        var operation = ProduceAsync();
        try { await foreach (var progress in events.Reader.ReadAllAsync(cancellation).ConfigureAwait(false)) yield return progress; }
        finally { lifetime.Cancel(); await operation.ConfigureAwait(false); }
        async Task ProduceAsync()
        {
            try
            {
                ValueTask Progress(TransferProgress progress, CancellationToken token) => events.Writer.WriteAsync(new("progress",
                    progress.Transferred.ToString(CultureInfo.InvariantCulture), progress.Total?.ToString(CultureInfo.InvariantCulture), progress.Attempt), token);
                var result = upload
                    ? await client.UploadFileAsync(new(request.Method), request.Destination, files, request.Path, Progress, request.Headers, lifetime.Token).ConfigureAwait(false)
                    : await client.DownloadFileAsync(request.Destination, files, request.Path, Progress, request.Headers, lifetime.Token).ConfigureAwait(false);
                await events.Writer.WriteAsync(new("complete", result.Transferred.ToString(CultureInfo.InvariantCulture),
                    Status: (int)result.Status, Destination: result.Destination), lifetime.Token).ConfigureAwait(false);
                events.Writer.TryComplete();
            }
            catch (Exception error) { events.Writer.TryComplete(error); }
        }
    }
    public ValueTask StartAsync(DesktopPluginContext context, CancellationToken cancellation) => ValueTask.CompletedTask;
    public ValueTask StopAsync(CancellationToken cancellation) { client.Dispose(); return ValueTask.CompletedTask; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(FileTransferRequest))]
[JsonSerializable(typeof(FileTransferEvent))]
internal partial class TransferJson : JsonSerializerContext;
