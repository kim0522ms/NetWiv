using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NetWiv.Desktop.Linux;

internal sealed partial class LinuxWindow
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<PendingResource, byte> _streaming = new();
    internal sealed record PendingResource(nint Request, long Navigation, CancellationTokenSource Cancellation);
    private sealed class HeaderCollection
    {
        internal List<KeyValuePair<string, string>> Values { get; } = [];
        internal Exception? Error { get; set; }
    }

    internal static void DispatchResource(LinuxWindow host, nint request)
    {
        using var scope = UiExecutionContext.Suppress();
        try
        {
            if (host._closed || !host._owner.Dispatcher.IsAdmissionOpen || Native.webkit_uri_scheme_request_get_web_view(request) != host._view)
            {
                FinishResource(request, new ResourceResponse(410, "text/plain", ReadOnlyMemory<byte>.Empty));
                return;
            }
            var uri = new Uri(Native.Utf8(Native.webkit_uri_scheme_request_get_uri(request)));
            var method = Native.Utf8(Native.webkit_uri_scheme_request_get_http_method(request));
            if (method is not ("GET" or "HEAD"))
            {
                FinishResource(request, new ResourceResponse(405, "text/plain", ReadOnlyMemory<byte>.Empty));
                return;
            }
            var pending = new PendingResource(Native.g_object_ref(request), host._navigation, new CancellationTokenSource());
            host._resources.Add(request, pending);
            var headers = ReadHeaders(request);
            // User code never executes inside the WebKit scheme callback.
            host._owner.Dispatcher.PostSystem(() => host.StartResource(pending, new ResourceRequest(uri, method, headers, ReadOnlyMemory<byte>.Empty)));
        }
        catch (Exception error) { host._owner.Fail(error); }
    }

    private static unsafe List<KeyValuePair<string, string>> ReadHeaders(nint request)
    {
        var headers = new HeaderCollection();
        var root = GCHandle.Alloc(headers);
        try
        {
            var nativeHeaders = Native.webkit_uri_scheme_request_get_http_headers(request);
            if (nativeHeaders != 0) Native.soup_message_headers_foreach(nativeHeaders,
                (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, void>)&CollectHeader, GCHandle.ToIntPtr(root));
        }
        finally { root.Free(); }
        if (headers.Error is { } error) throw new InvalidOperationException("Could not copy WebKit request headers.", error);
        return headers.Values;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void CollectHeader(nint name, nint value, nint data)
    {
        using var scope = UiExecutionContext.Suppress();
        var headers = (HeaderCollection)GCHandle.FromIntPtr(data).Target!;
        try { headers.Values.Add(new(Native.Utf8(name), Native.Utf8(value))); }
        catch (Exception error) { headers.Error = error; }
    }

    private void StartResource(PendingResource pending, ResourceRequest request)
    {
        if (_closed || pending.Navigation != _navigation || !IsCurrentResourceOwner(_resources, pending)) return;
        if (!_owner.Dispatcher.IsAdmissionOpen)
        {
            if (TryTakeResourceOwner(_resources, pending))
                try { FinishResource(pending.Request, new ResourceResponse(410, "text/plain", ReadOnlyMemory<byte>.Empty)); }
                finally { Native.g_object_unref(pending.Request); pending.Cancellation.Dispose(); }
            return;
        }
        using var scope = UiExecutionContext.Suppress();
        _ = RespondAsync(pending, request);
    }

    internal static bool IsCurrentResourceOwner(Dictionary<nint, PendingResource> resources, PendingResource pending) =>
        resources.TryGetValue(pending.Request, out var current) && ReferenceEquals(current, pending);

    internal static bool TryTakeResourceOwner(Dictionary<nint, PendingResource> resources, PendingResource pending) =>
        IsCurrentResourceOwner(resources, pending) && resources.Remove(pending.Request);

    private async Task RespondAsync(PendingResource pending, ResourceRequest request)
    {
        ResourceResponse response;
        try
        {
            response = _options.ResourceHandler is null
                ? new ResourceResponse(404, "text/plain", ReadOnlyMemory<byte>.Empty)
                : await _options.ResourceHandler(request, pending.Cancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { response = new ResourceResponse(410, "text/plain", ReadOnlyMemory<byte>.Empty); }
        catch { response = new ResourceResponse(500, "text/plain", ReadOnlyMemory<byte>.Empty); }
        bool transferred = false;
        try
        {
            await _owner.Dispatcher.InvokeSystemAsync(() =>
            {
                // A cancelled request was already released; WebKit may reuse its address.
                // Only the exact retained owner may consume the current dictionary entry.
                if (!TryTakeResourceOwner(_resources, pending)) return false;
                try
                {
                    if (_closed || pending.Navigation != _navigation)
                        FinishResource(pending.Request, new ResourceResponse(410, "text/plain", ReadOnlyMemory<byte>.Empty));
                    else if (request.Method == "HEAD" || response.BodyStream is null || response.BodyLength == 0)
                        FinishResource(pending.Request, response, request.Method == "HEAD");
                    else
                    {
                        StartStream(pending, response);
                        transferred = true;
                    }
                }
                finally
                {
                    Native.g_object_unref(pending.Request);
                    if (!transferred) pending.Cancellation.Dispose();
                }
                return true;
            });
        }
        catch (ObjectDisposedException) { } // Close already completed and released the retained request.
        catch (InvalidOperationException) when (_closed) { }
        catch (Exception error) { _owner.Fail(error); }
        finally
        {
            if (!transferred && response.BodyStream is { } body) await body.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void CancelResources(long beforeNavigation = long.MaxValue)
    {
        foreach (var stream in _streaming.Keys)
            if (stream.Navigation < beforeNavigation) CancelReader(stream.Cancellation);
        var pendingRequests = _resources.Values.Where(item => item.Navigation < beforeNavigation).ToArray();
        foreach (var pending in pendingRequests) _resources.Remove(pending.Request);
        foreach (var pending in pendingRequests)
        {
            _ = CancelResourceAsync(pending.Cancellation);
            try { FinishResource(pending.Request, new ResourceResponse(410, "text/plain", ReadOnlyMemory<byte>.Empty)); }
            finally { Native.g_object_unref(pending.Request); }
        }
    }

    private static async Task CancelResourceAsync(CancellationTokenSource cancellation)
    {
        try { await cancellation.CancelAsync().ConfigureAwait(false); }
        catch (AggregateException) { /* A user cancellation callback cannot interrupt native teardown. */ }
        finally { cancellation.Dispose(); }
    }

    internal static unsafe void FinishResource(nint request, ResourceResponse response, bool head = false)
    {
        var representationLength = response.RepresentationLength(head);
        // GMemoryInputStream owns a native copy. Its destroy callback runs only after WebKit is done.
        var body = head ? ReadOnlyMemory<byte>.Empty : response.Body;
        var bytes = Native.g_malloc((nuint)Math.Max(1, body.Length));
        body.Span.CopyTo(new Span<byte>((void*)bytes, body.Length));
        var stream = Native.g_memory_input_stream_new_from_data(bytes, body.Length,
            (nint)(delegate* unmanaged[Cdecl]<nint, void>)&FreeBytes);
        FinishWithStream(request, response, stream, body.Length, representationLength);
    }

    private static void FinishWithStream(nint request, ResourceResponse response, nint stream, long count, long representationLength)
    {
        try
        {
            var nativeResponse = Native.webkit_uri_scheme_response_new(stream, count);
            try
            {
                Native.webkit_uri_scheme_response_set_status(nativeResponse, (uint)response.Status, null);
                Native.webkit_uri_scheme_response_set_content_type(nativeResponse, response.ContentType);
                var headers = Native.soup_message_headers_new(1); // SOUP_MESSAGE_HEADERS_RESPONSE
                foreach (var header in response.Headers ?? [])
                    if (!header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                        && !header.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                        Native.soup_message_headers_append(headers, header.Key, header.Value);
                // set_http_headers replaces the native response's existing headers,
                // including the MIME header installed by set_content_type above.
                Native.soup_message_headers_append(headers, "Content-Type", response.ContentType);
                Native.soup_message_headers_append(headers, "Content-Length", representationLength.ToString(System.Globalization.CultureInfo.InvariantCulture));
                // transfer-full: WebKit owns headers after this call.
                Native.webkit_uri_scheme_response_set_http_headers(nativeResponse, headers);
                Native.webkit_uri_scheme_request_finish_with_response(request, nativeResponse);
            }
            finally { Native.g_object_unref(nativeResponse); }
        }
        finally { Native.g_object_unref(stream); }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void FreeBytes(nint data) { using var scope = UiExecutionContext.Suppress(); Native.g_free(data); }
}
