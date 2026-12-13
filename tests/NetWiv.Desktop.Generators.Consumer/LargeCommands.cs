using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using NetWiv.Desktop;
using NetWiv.Desktop.Generated;

internal sealed class LargeCommands : IAsyncDisposable
{
    private const int MiB = 1024 * 1024;
    private static int created, disposed;
    private bool closed;
    public LargeCommands() => Interlocked.Increment(ref created);
    public ValueTask DisposeAsync()
    {
        if (closed) throw new Exception("Double disposal.");
        closed = true;
        Interlocked.Increment(ref disposed);
        return default;
    }

    [DesktopEndpoint("large.echo", NamedArguments = true)]
    public string Echo(string text, [FromServices] LargeCommands same)
        => same == this && !closed ? text : throw new Exception("Lost call scope.");

    [DesktopEndpoint("large.upload", NamedArguments = true)]
    public async Task<int> Upload(int offset, Stream body, CancellationToken cancellation)
    {
        var buffer = new byte[16384];
        int count;
        while ((count = await body.ReadAsync(buffer, cancellation)) != 0) offset += count;
        return offset;
    }

    [DesktopEndpoint("large.binary", NamedArguments = true)]
    public Stream Binary(int size) => new OwnedStream(this, size);

    private sealed class OwnedStream(LargeCommands owner, int size) : MemoryStream(new byte[size])
    {
        protected override void Dispose(bool disposing)
        {
            if (owner.closed) throw new Exception("Scope closed before binary stream.");
            base.Dispose(disposing);
        }
    }

    [DesktopEndpoint("large.items")]
    public static async IAsyncEnumerable<int> Items([FromServices] LargeCommands owner,
        [EnumeratorCancellation] CancellationToken cancellation)
    {
        try
        {
            for (var i = 0; i < 3; i++)
            {
                await Task.Yield();
                cancellation.ThrowIfCancellationRequested();
                if (owner.closed) throw new Exception("Scope closed during iteration.");
                yield return i;
            }
        }
        finally { if (owner.closed) throw new Exception("Scope closed before iterator."); }
    }

    internal static void Configure(EndpointRegistry registry)
        => registry.SetJsonLimits("large.echo", MiB + 11, MiB + 2);

    internal static async Task Verify(IServiceScopeFactory scopes)
    {
        static JsonElement Json(string value)
        {
            using var doc = JsonDocument.Parse(value);
            return doc.RootElement.Clone();
        }
        static async Task Reject<T>(Func<Task> action) where T : Exception
        {
            try { await action(); }
            catch (T) { return; }
            throw new Exception("Expected " + typeof(T).Name);
        }
        var registry = new EndpointRegistry();
        DesktopEndpoints.Register(registry, scopes);
        Configure(registry);
        registry.SetJsonLimits("large.upload", responseBytes: 7);
        var permissions = new EndpointPermissions();
        foreach (var id in new[] { "large.echo", "large.upload", "large.binary", "large.items" })
            permissions.AllowBackend("relay", id);
        var allow = true;
        var decisions = 0;
        permissions.RequireRequestPolicy((request, _) =>
        {
            decisions++;
            return ValueTask.FromResult<JsonElement?>(allow ? request.Arguments : null);
        });
        using var host = new EndpointDispatcher(registry, permissions);
        using var other = new EndpointDispatcher(registry, permissions);
        var grant = host.CreateInvokeAuthorization("relay");
        var empty = Json("{}");
        var text = new string('a', MiB);
        var large = Json("{\"text\":\"" + text + "\"}");
        await Reject<UnauthorizedAccessException>(() => other.InvokeAsync(grant, "large.echo", large).AsTask());
        await Reject<UnauthorizedAccessException>(() => host.InvokeAsync(host.CreateInvokeAuthorization(), "large.echo", large).AsTask());
        if (created != 0 || decisions != 0) throw new Exception("Grant must precede policy and DI.");
        await Reject<JsonException>(() => host.InvokeAsync(grant, "large.echo", empty).AsTask());
        if (created != 0) throw new Exception("Argument validation must precede DI.");
        if ((await host.InvokeAsync(grant, "large.echo", large)).GetString() != text)
            throw new Exception("Large JSON changed.");
        try
        {
            await host.InvokeAsync(grant, "large.echo", Json("{\"text\":\"" + text + "x\"}"));
            throw new Exception("Oversize input accepted.");
        }
        catch (PayloadTooLargeException ex) when (ex.Kind == EndpointPayloadKind.Request && ex.LimitBytes == MiB + 11) { }
        if (created != 1 || decisions != 2) throw new Exception("Oversize input reached dispatch.");
        var args = Json("""{"offset":1}""");
        using var input = new MemoryStream(new byte[2 * MiB]);
        allow = false;
        await Reject<UnauthorizedAccessException>(() => host.InvokeUploadAsync(grant, "large.upload", args, input).AsTask());
        if (input.Position != 0 || created != 1) throw new Exception("Denied upload consumed.");
        allow = true;
        var sum = await host.InvokeUploadAsync(grant, "large.upload", args, input);
        if (sum.GetInt32() != 2 * MiB + 1 || !input.CanRead) throw new Exception("Upload ownership.");
        try
        {
            await host.InvokeUploadAsync(grant, "large.upload", Json("""{"offset":10000000}"""), input);
            throw new Exception("Oversize upload response accepted.");
        }
        catch (PayloadTooLargeException ex) when (ex.Kind == EndpointPayloadKind.Response && ex.LimitBytes == 7) { }
        using var output = new MemoryStream();
        var binary = Json("""{"size":2097152}""");
        await host.InvokeBinaryAsync(grant, "large.binary", binary, output);
        if (output.Length != 2 * MiB || !output.CanWrite) throw new Exception("Binary output ownership.");
        using var full = new MemoryStream(new byte[1]);
        await Reject<NotSupportedException>(() => host.InvokeBinaryAsync(grant, "large.binary", binary, full).AsTask());
        var count = 0;
        await host.InvokeItemsAsync(grant, "large.items", empty, async (item, _) =>
        {
            await Task.Yield();
            if (item.GetInt32() != count++) throw new Exception("Out of order.");
        });
        if (count != 3) throw new Exception("Missing items.");
        using var cancel = new CancellationTokenSource();
        await Reject<OperationCanceledException>(() => host.InvokeItemsAsync(grant, "large.items", empty,
            (_, _) => { cancel.Cancel(); return default; }, cancel.Token).AsTask());
        await Reject<IOException>(() => host.InvokeItemsAsync(grant, "large.items", empty,
            (_, _) => throw new IOException()).AsTask());
        host.Dispose();
        await Reject<OperationCanceledException>(() => host.InvokeAsync(grant, "large.echo", large).AsTask());
        VerifyClosed();
        Console.WriteLine("PASS standalone generated dispatch, large JSON, uploads, binary, async items, policy and scope disposal");
    }

    internal static void VerifyClosed()
    {
        if (created != disposed) throw new Exception($"Leaked scopes: {created} created, {disposed} disposed.");
    }
}
