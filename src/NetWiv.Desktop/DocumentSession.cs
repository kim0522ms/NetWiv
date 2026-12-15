using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NetWiv.Desktop;

internal sealed partial class DocumentSession
{
    private const int MaximumMessageBytes = EndpointRegistry.DefaultRequestBytes;
    private int maximumEnvelope = MaximumMessageBytes;
    private const int MaximumPendingRequests = 256;
    // Opting into larger JSON must not multiply the existing per-document queue budget.
    private const long MaximumQueuedBytes = (long)MaximumMessageBytes * MaximumPendingRequests;
    private readonly object gate = new();
    private readonly IDocumentOwner window;
    private readonly EndpointRegistry endpoints;
    private readonly EndpointPermissions permissions;
    private readonly Dictionary<string, Request> pending = new(StringComparer.Ordinal);
    private int sendingResults;
    private long queuedBytes;
    // At most 32 unacknowledged items across this view, each at most 256 KiB JSON.
    private readonly SemaphoreSlim streamBudget = new(32, 32);
    // One inbound 48 KiB chunk is reserved for each admitted upload.
    private readonly SemaphoreSlim uploadBudget = new(32, 32);
    private string? epoch;
    private string? capability;
    private Uri? source;
    private string? documentNonce;
    private string? deliveryPrefix;
    private CancellationTokenSource? documentLifetime;
    internal DocumentSession(IDocumentOwner window, EndpointRegistry endpoints, EndpointPermissions permissions)
        => (this.window, this.endpoints, this.permissions) = (window, endpoints, permissions);

    internal DocumentActivation Commit(Uri uri, string nonce, DocumentTransportFeatures features = DocumentTransportFeatures.None)
    {
        if (features is not (DocumentTransportFeatures.None or DocumentTransportFeatures.BinaryReplies))
            throw new ArgumentOutOfRangeException(nameof(features));
        ArgumentException.ThrowIfNullOrWhiteSpace(nonce);
        if (!uri.IsAbsoluteUri || uri.UserInfo.Length != 0)
            throw new ArgumentException("A committed document requires an absolute URL without credentials.", nameof(uri));
        Invalidate();
        // Advertise only grants for this origin. Legacy messages retain their whole-envelope ceiling.
        var custom = endpoints.CustomRequests.Where(pair => permissions.Allows(pair.Key, uri, window.LocalBase)).ToArray();
        var limits = string.Join(",", custom.Select(pair => "[" + Quote(pair.Key) + "," +
            EnvelopeLimit(pair.Value).ToString(CultureInfo.InvariantCulture) + "]"));
        string nextEpoch, token;
        lock (gate)
        {
            maximumEnvelope = custom.Select(pair => EnvelopeLimit(pair.Value)).Append(MaximumMessageBytes).Max();
            nextEpoch = epoch = Guid.NewGuid().ToString("N");
            token = capability = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            source = uri;
            documentNonce = nonce;
            deliveryPrefix = "if(this.__NETWIV_DOCUMENT_NONCE__===" + Quote(nonce) + "){this.__NETWIV_DESKTOP__?.receive(";
            documentLifetime = new CancellationTokenSource();
        }
        // The transport is installed by the backend in the main frame at document start.
        // The backend must guard this script with its captured per-document nonce.
        var script = "(()=>{const host=this;if(host.__NETWIV_DOCUMENT_NONCE__!==" + Quote(nonce) + ")return;"
            + "const expectedOrigin=" + Quote(SerializedOrigin(uri)) + ";"
            + "if(host.__NETWIV_DOCUMENT_ORIGIN__!==expectedOrigin)return;"
            + "const origin=Object.getOwnPropertyDescriptor(host,'__NETWIV_DOCUMENT_ORIGIN__');"
            + "if(!origin||origin.writable||origin.configurable||origin.value!==expectedOrigin)return;"
            + "const nativePost=host.__NETWIV_NATIVE_POST__;if(typeof nativePost!=='function')return;"
            + "const epoch=" + Quote(nextEpoch) + ",capability=" + Quote(token) + ";const listeners=new Set();let active=true;"
            + "const sizes=new Map([" + limits + "]);const limit=id=>sizes.get(id)??1048576;"
            + "const bridge=Object.freeze({protocol:Object.freeze({major:1,minor:0}),epoch,get active(){return active;},assetBase:" + Quote(window.LocalBase.AbsoluteUri) + ","
            + "envelopeLimit:id=>limit(id)-capability.length-16,"
            + "supportsFileObjects:nativePost.supportsFileObjects===true,"
            + "postMessage(json,file){if(!active)throw new Error('The document is closed.');const m=JSON.parse(json);m.epoch=epoch;m.capability=capability;const payload=JSON.stringify(m);"
            + "if(payload.length*3>limit(m.endpoint)&&new TextEncoder().encode(payload).byteLength>limit(m.endpoint))throw new Error('The native message is too large.');nativePost(payload,file,m);},"
            + "subscribe(listener){if(!active){listener({type:'closed',version:1,epoch});return()=>{};}listeners.add(listener);return()=>listeners.delete(listener);},"
            + "receive(message){if(message.epoch!==epoch)return;if(message.type==='closed')active=false;for(const listener of [...listeners]){try{listener(message);}catch{}}"
            + "if(message.type==='closed')listeners.clear();}});"
            + (features == DocumentTransportFeatures.BinaryReplies
                ? "const bind=Object.getOwnPropertyDescriptor(host,'__NETWIV_BIND_BINARY_RECEIVER__');"
                    + "if(!bind||bind.configurable||bind.writable||typeof bind.value!=='function')throw new Error('The native binary receiver is unavailable.');"
                    + "bind.value(bridge.receive,epoch);"
                : "")
            + "host.__NETWIV_DESKTOP__?.receive({type:'closed',version:1,epoch:host.__NETWIV_DESKTOP__.epoch,"
            + "error:{code:'document_closed',message:'The document connection was replaced.'}});"
            + "Object.defineProperty(host,'__NETWIV_DESKTOP__',{value:bridge,configurable:true,writable:false});"
            + "host.addEventListener?.('pagehide',()=>bridge.receive({type:'closed',version:1,epoch,"
            + "error:{code:'document_closed',message:'The document is no longer active.'}}),{once:true});"
            + "host.dispatchEvent?.(new Event('netwiv:desktop-ready'));})();";
        return new(nextEpoch, token, script);
    }

    internal bool IsCurrent(string candidate) { lock (gate) return epoch == candidate; }
    internal string? CurrentEpoch { get { lock (gate) return epoch; } }
    internal CancellationToken Lifetime { get { lock (gate) return documentLifetime?.Token ?? new CancellationToken(true); } }

    internal void Invalidate() => _ = InvalidateAsync();

    internal Task InvalidateAsync()
    {
        Request[] abandoned;
        string? oldEpoch, oldNonce;
        CancellationTokenSource? oldLifetime;
        lock (gate)
        {
            oldEpoch = epoch;
            oldNonce = documentNonce;
            epoch = capability = null;
            source = null;
            documentNonce = null;
            deliveryPrefix = null;
            oldLifetime = documentLifetime;
            documentLifetime = null;
            abandoned = pending.Values.ToArray();
            pending.Clear();
            sendingResults = 0;
            queuedBytes = 0;
            evaluations.Clear();
        }
        foreach (var request in abandoned) request.Cancel();
        var revoked = oldLifetime is null ? Task.CompletedTask : RevokeDocumentAsync(oldLifetime);
        if (oldEpoch is not null) window.OnDocumentInvalidated(oldEpoch);
        if (oldEpoch is not null && oldNonce is not null)
            _ = window.NotifyDocumentClosedAsync(oldNonce, "if(this.__NETWIV_DOCUMENT_NONCE__===" + Quote(oldNonce)
                + "){this.__NETWIV_DESKTOP__?.receive({type:'closed',version:1,epoch:" + Quote(oldEpoch)
                + ",error:{code:'document_closed',message:'The document is no longer active.'}});}");
        return revoked;
    }

    private static async Task RevokeDocumentAsync(CancellationTokenSource lifetime)
    {
        try { await lifetime.CancelAsync().ConfigureAwait(false); }
        catch { /* Document observers must not throw through native invalidation. */ }
        finally { lifetime.Dispose(); }
    }

    private static int EnvelopeLimit(EndpointRegistry.Endpoint endpoint) =>
        endpoint.Limits.RequestBytes > MaximumMessageBytes ? endpoint.Limits.RequestBytes + 1024 : MaximumMessageBytes;

    private static bool ExceedsLimit(JsonElement root, int bytes, EndpointRegistry.Endpoint endpoint)
    {
        if (bytes > EnvelopeLimit(endpoint)) return true;
        var limit = endpoint.Limits.RequestBytes;
        return bytes > limit && root.TryGetProperty("args"u8, out var args)
            && Encoding.UTF8.GetByteCount(args.GetRawText()) > limit;
    }

    internal void Receive(NativeWebMessage native) =>
        Receive(native.Json.AsMemory(), native.Source, native.Frame, native.BrowserFilePath);

    internal void ReceiveBorrowed(ReadOnlyMemory<char> text, Uri origin, NativeFrameKind frame, string? filePath)
    {
        using var scope = UiExecutionContext.Suppress();
        Receive(text, origin, frame, filePath);
    }

    // The UTF-16 Parse overload transcodes synchronously into JsonDocument's own
    // UTF-8 storage. No queued request or handler may retain the borrowed text.
    private void Receive(ReadOnlyMemory<char> text, Uri? sender, NativeFrameKind frame, string? filePath)
    {
        JsonDocument? json = null;
        try
        {
            var ceiling = Volatile.Read(ref maximumEnvelope);
            if (frame == NativeFrameKind.Subframe || text.Length > ceiling) return;
            int bytes = Encoding.UTF8.GetByteCount(text.Span);
            if (bytes > ceiling) return;
            json = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 64 });
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !ReadString(root, "id"u8, out var id) || id.Length is 0 or > 256
                || !root.TryGetProperty("epoch"u8, out var requestedEpochValue) || requestedEpochValue.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("capability"u8, out var token) || token.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("version"u8, out var version) || !version.TryGetInt32(out var protocol) || protocol != 1
                || !ReadMessageType(root, out var type)) return;
            bool streams = type is "stream" or "duplex";
            bool uploads = type is "upload" or "duplex";
            if (bytes > MaximumMessageBytes && type != "invoke" && !streams && !uploads) return;
            string requestedEpoch;
            Request? request = null;
            EndpointRegistry.Endpoint? endpoint = null;
            Uri? origin;
            string? denial = null;
            lock (gate)
            {
                if (epoch is null || !requestedEpochValue.ValueEquals(epoch) || !token.ValueEquals(capability) || source is null) return;
                requestedEpoch = epoch;
                if (frame == NativeFrameKind.MainFrame && sender is null) return;
                if (sender is not null && !EndpointPermissions.SameOrigin(sender, source)) return;
                origin = source;
                if (type == "script-result")
                {
                    if (evaluations.TryGetValue(id, out var evaluation)) evaluation.Receive(root);
                    return;
                }
                if (type == "cancel")
                {
                    pending.TryGetValue(id, out request);
                }
                else if (type == "credit")
                {
                    if (!pending.TryGetValue(id, out request) || request.Credit is null) return;
                    if (!ReadString(root, "sequence"u8, out var sequenceText)
                        || !TryReadSequence(sequenceText, out var sequence) || !request.Credit.Acknowledge(sequence))
                        denial = "protocol_error";
                }
                else if (type is "upload-item" or "upload-end")
                {
                    if (!pending.TryGetValue(id, out request) || request.Upload is null) return;
                    if (!ReadString(root, "sequence"u8, out var sequenceText)
                        || !TryReadSequence(sequenceText, out var sequence)) denial = "protocol_error";
                    else if (type == "upload-end") { if (!request.Upload.End(sequence)) denial = "protocol_error"; }
                    else if (!root.TryGetProperty("encoding"u8, out var encoding) || encoding.ValueKind != JsonValueKind.String || !encoding.ValueEquals("base64"u8)
                        || !root.TryGetProperty("data"u8, out var data) || data.ValueKind != JsonValueKind.String
                        || !request.Upload.Item(sequence, data, text.Span)) denial = "protocol_error";
                }
                else if (type == "invoke" || streams || uploads)
                {
                    if (pending.ContainsKey(id)) return; // One terminal owner per document/request ID.
                    if (!ReadString(root, "endpoint"u8, out var endpointId) || endpointId.Length is 0 or > 256
                        || !permissions.Allows(endpointId, source, window.LocalBase) || !endpoints.TryGet(endpointId, out endpoint))
                        denial = "permission_denied";
                    else if (ExceedsLimit(root, bytes, endpoint)) denial = "message_too_large";
                    else if ((type == "invoke" && endpoint.Invoke is null) || (type == "upload" && endpoint.Upload is null)
                        || (streams && (endpoint.StreamUpload != uploads || endpoint.Items is null && endpoint.Binary is null))) denial = "invalid_endpoint_kind";
                    else if (streams && (!root.TryGetProperty("credits", out var creditsValue)
                        || !creditsValue.TryGetInt32(out var credits) || credits is < 1 or > 32)) denial = "invalid_arguments";
                    // Reserve output space before invoking a potentially mutating operation.
                    // Streaming items are separately bounded by the document credit budget.
                    else if (pending.Count + sendingResults >= MaximumPendingRequests ||
                        queuedBytes + Math.Max(bytes, streams ? 0 : endpoint.Limits.ResponseBytes) > MaximumQueuedBytes)
                        denial = "busy";
                    else if (uploads && !uploadBudget.Wait(0)) denial = "busy";
                    else
                    {
                        request = new Request(id, epoch, streams ? root.GetProperty("credits").GetInt32() : 0,
                            streamBudget, documentLifetime!.Token, CreditBlocked)
                        {
                            EndpointId = endpointId,
                            BinaryBytes = streams && root.TryGetProperty("binaryBytes", out var binaryBytes)
                                && binaryBytes.ValueKind == JsonValueKind.True,
                            BrowserFilePath = endpointId == "desktop.webview.getFilePath" ? filePath : null,
                            DocumentNonce = documentNonce!,
                            DeliveryPrefix = deliveryPrefix!,
                            ReservedBytes = Math.Max(bytes, streams ? 0 : endpoint.Limits.ResponseBytes),
                            InputDocument = json
                        };
                        json = null; // The request owns its parsed arguments until execution/iteration is finished.
                        if (uploads)
                        {
                            var upload = request;
                            upload.Upload = new UploadBody(sequence => UploadConsumedAsync(upload, sequence),
                                () => uploadBudget.Release(), upload.Token);
                        }
                        pending.Add(id, request);
                        queuedBytes += request.ReservedBytes;
                    }
                }
                else return;
            }
            if (type == "cancel") { request?.Cancel(); return; }
            if (type == "credit") { if (denial is not null) request!.Fail(denial); return; }
            if (type is "upload-item" or "upload-end") { if (denial is not null) request!.Fail(denial); return; }
            if (denial is not null)
            {
                _ = SendAsync(requestedEpoch, streams ? StreamEnd(id, requestedEpoch, 0, denial)
                    : Result(id, requestedEpoch, null, denial));
                return;
            }
            var args = root.TryGetProperty("args"u8, out var value) ? value : default;
            var accepted = request!;
            var target = endpoint!;
            try
            {
                var admission = window.Dispatcher.InvokeAsync(() =>
                {
                    _ = accepted.Credit is not null ? Task.Run(() => ExecuteStreamAsync(accepted, target, args, origin!))
                        : accepted.Upload is not null ? Task.Run(() => ExecuteUploadAsync(accepted, target, args, origin!))
                        : ExecuteAsync(accepted, target, args, origin!);
                    return true;
                });
                _ = ObserveAdmissionAsync(accepted, admission);
            }
            catch (InvalidOperationException error)
            {
                lock (gate)
                {
                    RemovePending(accepted);
                }
                accepted.Dispose();
                window.FailIfRunning(error);
            }
        }
        catch (JsonException) { }
        catch (InvalidOperationException) { }
        catch (ArgumentException) { }
        finally { json?.Dispose(); }
    }

    private bool RemovePending(Request request)
    {
        if (!pending.TryGetValue(request.Id, out var current) || !ReferenceEquals(current, request)) return false;
        pending.Remove(request.Id);
        queuedBytes -= request.ReservedBytes;
        return true;
    }

    private async Task ObserveAdmissionAsync(Request request, ValueTask<bool> admission)
    {
        try { await admission.ConfigureAwait(false); }
        catch (Exception error)
        {
            lock (gate)
            {
                RemovePending(request);
            }
            request.Dispose();
            window.FailIfRunning(error);
        }
    }

    private async Task ExecuteAsync(Request request, EndpointRegistry.Endpoint endpoint, JsonElement args, Uri origin)
    {
        lock (gate)
        {
            if (epoch != request.Epoch || !pending.TryGetValue(request.Id, out var current) || !ReferenceEquals(current, request))
            {
                request.Dispose();
                return;
            }
            // Claim execution atomically against invalidation. Already executing endpoint work is
            // cooperatively cancelled; successful mutations are never reported as rolled back.
        }
        SerializedJson? value = null;
        string? error = null;
        using var execution = UiExecutionContext.Enter(new UiExecutionLease(() => IsCurrent(request.Epoch), request.DocumentLifetime));
        try
        {
            request.Token.ThrowIfCancellationRequested();
            var context = CreateContext(request, origin);
            var policy = permissions.ApplyRequestPolicyAsync(request.EndpointId, args, context, request.Token, endpoint.Limits.RequestBytes);
            var deferred = !policy.IsCompletedSuccessfully;
            args = deferred ? await policy.ConfigureAwait(false) : policy.Result;
            ValidateRequest(request);
            if (request.EndpointId == "desktop.webview.getFilePath" && request.BrowserFilePath is null)
            {
                error = "file_path_unavailable";
            }
            else if (deferred)
            {
                var operation = await window.Dispatcher.InvokeAsync(() =>
                {
                    ValidateRequest(request);
                    return endpoint.Invoke!(args, context, request.Token);
                }).ConfigureAwait(false);
                value = await operation.ConfigureAwait(false);
            }
            else value = await endpoint.Invoke!(args, context, request.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { error = "cancelled"; }
        catch (JsonException) { error = "invalid_arguments"; }
        catch (EndpointRequestDeniedException) { error = "permission_denied"; }
        catch (PayloadTooLargeException) { error = "message_too_large"; }
        catch { error = "endpoint_failed"; }
        await FinishResultAsync(request, value, error).ConfigureAwait(false);
    }

    private EndpointContext CreateContext(Request request, Uri origin) => new(window.WindowId, origin, request.Epoch)
    {
        WebViewId = window.WebViewId,
        BrowserFilePath = request.BrowserFilePath,
        DocumentLifetime = request.DocumentLifetime
    };

    private void ValidateRequest(Request request)
    {
        request.Token.ThrowIfCancellationRequested();
        lock (gate)
        {
            if (epoch != request.Epoch || !pending.TryGetValue(request.Id, out var current) || !ReferenceEquals(current, request))
                throw new OperationCanceledException(request.DocumentLifetime);
        }
    }

    private async Task SendAsync(string targetEpoch, string result)
    {
        string? nonce;
        string? prefix;
        lock (gate)
        {
            nonce = epoch == targetEpoch ? documentNonce : null;
            prefix = epoch == targetEpoch ? deliveryPrefix : null;
        }
        if (nonce is null) return;
        await SendScriptAsync(targetEpoch, nonce, prefix + result + ");}").ConfigureAwait(false);
    }

    private async Task SendScriptAsync(string targetEpoch, string nonce, string script)
    {
        lock (gate) { if (epoch != targetEpoch || documentNonce != nonce) return; }
        try { await window.DeliverAsync(targetEpoch, nonce, script).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!IsCurrentDocument(targetEpoch, nonce)) { }
        catch (Exception error) { window.FailIfRunning(error); }
    }

    private bool IsCurrentDocument(string targetEpoch, string nonce)
    {
        lock (gate) return epoch == targetEpoch && documentNonce == nonce;
    }

    private static string SerializedOrigin(Uri uri)
    {
        var host = uri.HostNameType == UriHostNameType.IPv6 ? "[" + uri.IdnHost.Trim('[', ']') + "]" : uri.IdnHost;
        return uri.Scheme + "://" + host + (uri.IsDefaultPort || uri.Port < 0 ? "" : ":" + uri.Port.ToString(CultureInfo.InvariantCulture));
    }

    private static bool TryReadSequence(string text, out long sequence)
    {
        sequence = 0;
        return (text.Length == 1 || text.Length > 1 && text[0] != '0')
            && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out sequence);
    }

    private static bool ReadMessageType(JsonElement root, out string type)
    {
        type = "";
        if (!root.TryGetProperty("type"u8, out var value) || value.ValueKind != JsonValueKind.String) return false;
        if (value.ValueEquals("invoke"u8)) type = "invoke";
        else if (value.ValueEquals("script-result"u8)) type = "script-result";
        else if (value.ValueEquals("stream"u8)) type = "stream";
        else if (value.ValueEquals("upload"u8)) type = "upload";
        else if (value.ValueEquals("duplex"u8)) type = "duplex";
        else if (value.ValueEquals("credit"u8)) type = "credit";
        else if (value.ValueEquals("cancel"u8)) type = "cancel";
        else if (value.ValueEquals("upload-item"u8)) type = "upload-item";
        else if (value.ValueEquals("upload-end"u8)) type = "upload-end";
        return type.Length != 0;
    }

    private static bool ReadString(JsonElement root, ReadOnlySpan<byte> name, out string value)
    {
        value = "";
        if (!root.TryGetProperty(name, out var item) || item.ValueKind != JsonValueKind.String) return false;
        value = item.GetString()!;
        return true;
    }

    private static string Quote(string value) => JsonSerializer.Serialize(value, WireJsonContext.Default.String);
    private static string Result(string id, string epoch, JsonElement? value, string? error)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("type", "result");
            writer.WriteNumber("version", 1);
            writer.WriteString("id", id);
            writer.WriteString("epoch", epoch);
            writer.WriteBoolean("ok", error is null);
            if (error is null)
            {
                writer.WritePropertyName("value");
                if (value is { } payload) payload.WriteTo(writer); else writer.WriteNullValue();
            }
            else
            {
                writer.WriteStartObject("error");
                writer.WriteString("code", error);
                writer.WriteString("message", error switch
                {
                    "permission_denied" => "The endpoint is not allowed for this document.",
                    "busy" => "Too many pending requests.",
                    "cancelled" => "The request was cancelled.",
                    "message_too_large" => "The endpoint payload exceeds its configured limit.",
                    "invalid_arguments" => "The endpoint arguments are invalid.",
                    "file_path_unavailable" => "The browser file has no available local path.",
                    _ => "The endpoint failed."
                });
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private sealed class Request : IDisposable
    {
        private readonly object lifetimeGate = new();
        private readonly CancellationTokenSource cancellation = new();
        private Task cancellationCallbacks = Task.CompletedTask;
        private bool disposed;
        private bool cancellationStarted;
        private string? failure;
        public Request(string id, string epoch, int credits = 0, SemaphoreSlim? budget = null, CancellationToken documentLifetime = default, Action? creditBlocked = null)
        {
            Id = id;
            Epoch = epoch;
            Token = cancellation.Token;
            Credit = credits == 0 ? null : new StreamCredit(credits, budget!, creditBlocked);
            DocumentLifetime = documentLifetime;
        }
        public string Id { get; }
        public string EndpointId { get; init; } = "";
        public string? BrowserFilePath { get; init; }
        public string DocumentNonce { get; init; } = "";
        public string DeliveryPrefix { get; init; } = "";
        internal bool BinaryBytes { get; init; }
        public int ReservedBytes { get; init; }
        public JsonDocument? InputDocument { get; init; }
        private string? jsonIdentity;
        private string? streamPrefix;
        internal string JsonIdentity => jsonIdentity ??= "\"id\":" + Quote(Id) + ",\"epoch\":" + Quote(Epoch);
        internal string StreamPrefix => streamPrefix ??= "{\"type\":\"stream-item\",\"version\":1," + JsonIdentity + ",\"sequence\":\"";
        public string Epoch { get; }
        public CancellationToken Token { get; }
        public bool CancellationRequested { get { lock (lifetimeGate) return cancellationStarted; } }
        public StreamCredit? Credit { get; }
        public UploadBody? Upload { get; set; }
        public CancellationToken DocumentLifetime { get; }
        public string? Failure { get { lock (lifetimeGate) return failure; } }
        public void Fail(string code)
        {
            lock (lifetimeGate) failure ??= code;
            Cancel();
        }
        public void Cancel()
        {
            Task callbacks;
            lock (lifetimeGate)
            {
                if (disposed || cancellationStarted) return;
                cancellationStarted = true;
                Credit?.Revoke();
                Upload?.Revoke();
                // Revocation is synchronous, while user callbacks execute outside the native frame.
                callbacks = cancellationCallbacks = cancellation.CancelAsync();
            }
            _ = ObserveAsync(callbacks, dispose: false);
        }
        public void Dispose()
        {
            Task callbacks;
            lock (lifetimeGate)
            {
                if (disposed) return;
                disposed = true;
                callbacks = cancellationCallbacks;
            }
            _ = ObserveAsync(callbacks, dispose: true);
        }
        private async Task ObserveAsync(Task callbacks, bool dispose)
        {
            try { await callbacks.ConfigureAwait(false); }
            catch { /* A user cancellation callback cannot escape the request boundary. */ }
            finally { if (dispose) { Upload?.Dispose(); Credit?.Dispose(); InputDocument?.Dispose(); cancellation.Dispose(); } }
        }
    }
}

[JsonSerializable(typeof(string))]
internal partial class WireJsonContext : JsonSerializerContext;
