using System.Text.Json;
using NetWiv.Desktop;

internal sealed class ScopedCommands : IAsyncDisposable
{
    private static int disposed;

    public ValueTask DisposeAsync() { disposed++; return ValueTask.CompletedTask; }

    [DesktopEndpoint("scoped.sum")]
    public async Task<int> Sum(int left, [FromServices] ScopedCommands service, int? right,
        EndpointContext context, CancellationToken cancellation)
    {
        await Task.Yield();
        if (!ReferenceEquals(this, service) || !context.IsBackend || !cancellation.CanBeCanceled)
            throw new InvalidOperationException("Scoped dependencies or call context lost.");
        return left + (right ?? 1);
    }

    [DesktopEndpoint("scoped.clear")]
    public ValueTask Clear() => ValueTask.CompletedTask;

    [DesktopEndpoint("scoped.fail")]
    public void Fail() => throw new InvalidOperationException("scope failure");

    private static readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);

    [DesktopEndpoint("scoped.wait")]
    public async Task Wait(CancellationToken cancellation)
    {
        Started.SetResult();
        await Task.Delay(Timeout.Infinite, cancellation);
    }

    [DesktopEndpoint("notify", NamedArguments = true)]
    public static void Notify(string message)
    {
        if (message != "hello") throw new InvalidOperationException("Named argument mismatch.");
    }

    [DesktopEndpoint("no-result")]
    public static Task NoResult() => Task.CompletedTask;

    [DesktopEndpoint("scoped.echo")]
    public Stream Echo(Stream body) => body;

    [DesktopEndpoint("scoped.pieces")]
    public async IAsyncEnumerable<int> Pieces(Stream body, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellation)
    {
        byte[] part = new byte[1];
        while (await body.ReadAsync(part, cancellation) != 0) yield return part[0];
    }

    internal static async Task Verify(DesktopSession session, InvokeAuthorization relay)
    {
        static JsonElement Parse(string json)
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }
        var result = await session.InvokeAsync(relay, "scoped.sum", Parse("""{"right":null,"left":41}"""));
        if (result.GetInt32() != 42 || disposed != 1) throw new Exception("Scoped dispatch or disposal failed.");
        foreach (var invalid in new[] { "{}", "null", """{"left":1}""", """{"left":1,"left":2}""",
            """{"left":null,"right":2}""", """{"left":1,"right":2,"service":null}""" })
        {
            try { await session.InvokeAsync(relay, "scoped.sum", Parse(invalid)); throw new Exception("Invalid named input accepted."); }
            catch (JsonException) { }
        }
        foreach (var id in new[] { "scoped.clear", "no-result", "notify" })
        {
            var args = Parse(id == "notify" ? """{"message":"hello"}""" : "{}");
            if ((await session.InvokeAsync(relay, id, args)).ValueKind != JsonValueKind.Null)
                throw new Exception("Expected a null response.");
        }
        try { await session.InvokeAsync(relay, "scoped.fail", Parse("{}")); throw new Exception("Expected failure."); }
        catch (InvalidOperationException ex) when (ex.Message == "scope failure") { }
        using var cancellation = new CancellationTokenSource();
        var pending = session.InvokeAsync(relay, "scoped.wait", Parse("{}"), cancellation.Token);
        await Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        try { await pending; throw new Exception("Expected cancellation."); }
        catch (OperationCanceledException) { }
        if (disposed != 4) throw new Exception("Scopes must be disposed on success, failure and cancellation.");
        using var source = new MemoryStream([1, 2, 3]);
        using var destination = new MemoryStream();
        await session.InvokeUploadBinaryAsync(relay, "scoped.echo", Parse("{}"), source, destination);
        if (disposed != 5 || !source.CanRead || !destination.CanWrite || !source.ToArray().SequenceEqual(destination.ToArray()))
            throw new Exception("Upload ownership or scope lifetime failed during binary echo.");
        source.Position = 0;
        using var stop = new CancellationTokenSource();
        try
        {
            await session.InvokeUploadItemsAsync(relay, "scoped.pieces", Parse("{}"), source, (item, token) =>
            {
                if (disposed != 5 || source.Position != 1 || item.GetInt32() != 1)
                    throw new Exception("Response items were buffered or the scope ended early.");
                stop.Cancel();
                return ValueTask.CompletedTask;
            }, stop.Token);
            throw new Exception("Expected duplex cancellation.");
        }
        catch (OperationCanceledException) { }
        if (disposed != 6 || !source.CanRead || source.Position != 1)
            throw new Exception("A cancelled upload stream lost caller ownership or leaked its scope.");
    }
}
