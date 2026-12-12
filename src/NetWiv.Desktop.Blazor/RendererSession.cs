using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Microsoft.JSInterop.Infrastructure;

namespace NetWiv.Desktop.Blazor;

internal sealed class RendererSession : IAsyncDisposable
{
    private const string Disconnected = "The NetWiv Blazor document disconnected.";
    private readonly object gate = new();
    private readonly Channel<string> outgoing = Channel.CreateBounded<string>(new BoundedChannelOptions(128)
    { SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.Wait });
    private readonly HashSet<long> pendingJs = [];
    private readonly BlazorRenderer renderer;
    private readonly RendererDispatcher dispatcher;
    private readonly BlazorWindowOptions options;
    private readonly Action<Exception> fail;
    private JSRuntime? runtime;
    private bool active = true;
    private bool attached;
    private Task? disposal;

    internal RendererSession(IServiceProvider services, Uri origin, BlazorWindowOptions options,
        string epoch, Func<Uri, Task> navigate, Action<Exception> fail, CancellationToken documentLifetime = default,
        Func<bool>? isDocumentCurrent = null)
    {
        this.options = options;
        this.fail = fail;
        Epoch = epoch;
        DocumentLifetime = documentLifetime;
        dispatcher = new RendererDispatcher(Observe);
        renderer = new BlazorRenderer(services, dispatcher, origin, options.HostPage, Send, navigate, fail,
            () => Active && !DocumentLifetime.IsCancellationRequested && (isDocumentCurrent?.Invoke() ?? true));
    }

    internal string Epoch { get; }
    internal CancellationToken DocumentLifetime { get; }
    internal bool Active { get { lock (gate) return active; } }
    internal ChannelReader<string> Messages => outgoing.Reader;

    internal Task InitializeAsync() => dispatcher.InvokeAsync(async () =>
    {
        foreach (var root in options.RootComponents)
            await renderer.AddRootComponentAsync(root.ComponentType, root.Selector,
                ParameterView.FromDictionary(new Dictionary<string, object?>(root.Parameters)));
    });

    internal Task ReceiveAsync(string message, CancellationToken cancellation, Func<bool>? isDocumentCurrent = null) => dispatcher.InvokeAsync(() =>
    {
        cancellation.ThrowIfCancellationRequested();
        if (!Active || isDocumentCurrent is not null && !isDocumentCurrent())
        {
            Retire();
            throw new OperationCanceledException("The Blazor document disconnected.");
        }
        using var parsed = Parse(message);
        var values = parsed.RootElement;
        if (values[0].GetString() == "AttachPage")
        {
            if (attached) throw new InvalidOperationException("This Blazor document is already attached.");
            attached = true;
        }
        if (values[0].GetString() == "EndInvokeJS" && values.GetArrayLength() >= 4 && values[3].ValueKind == JsonValueKind.String)
        {
            using var result = JsonDocument.Parse(values[3].GetString()!);
            var array = result.RootElement;
            if (array.ValueKind == JsonValueKind.Array && array.GetArrayLength() == 3
                && array[0].TryGetInt64(out long id) && array[1].ValueKind is JsonValueKind.True or JsonValueKind.False)
                lock (gate) pendingJs.Remove(id);
        }
        renderer.Receive(message);
    });

    private void Send(string message)
    {
        long? call = null;
        using (var parsed = Parse(message))
        {
            var values = parsed.RootElement;
            if (values[0].GetString() == "BeginInvokeJS" && values.GetArrayLength() > 1 && values[1].TryGetInt64(out long id) && id > 0)
                call = id;
        }
        bool retired;
        JSRuntime? current;
        lock (gate)
        {
            retired = !active;
            current = runtime;
            if (call is { } taskId && (!retired || current is null))
            {
                if (pendingJs.Count >= 4096) throw new InvalidOperationException("The Blazor document exceeded its pending JavaScript call limit.");
                pendingJs.Add(taskId);
            }
        }
        if (retired)
        {
            if (call is { } taskId && current is not null) FailJs(current, taskId);
            return;
        }
        if (!outgoing.Writer.TryWrite(message))
        {
            var error = new InvalidOperationException("The Blazor document exceeded its outgoing message limit.");
            fail(error);
            throw error;
        }
    }

    private static JsonDocument Parse(string message)
    {
        if (!message.StartsWith("__bwv:", StringComparison.Ordinal)) throw new ArgumentException("Invalid Blazor protocol prefix.");
        var parsed = JsonDocument.Parse(message.AsMemory(6));
        if (parsed.RootElement.ValueKind == JsonValueKind.Array && parsed.RootElement.GetArrayLength() > 0
            && parsed.RootElement[0].ValueKind == JsonValueKind.String) return parsed;
        parsed.Dispose();
        throw new ArgumentException("Invalid Blazor protocol envelope.");
    }

    internal void Retire()
    {
        lock (gate) active = false;
        outgoing.Writer.TryComplete();
    }

    public ValueTask DisposeAsync()
    {
        lock (gate) return new ValueTask(disposal ??= DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        await Task.Yield();
        Retire();
        await dispatcher.InvokeAsync(async () =>
        {
            await renderer.TryDispatchAsync(services => runtime = (JSRuntime)services.GetRequiredService<IJSRuntime>());
            long[] calls;
            lock (gate) { calls = pendingJs.ToArray(); pendingJs.Clear(); }
            if (runtime is not null) foreach (long id in calls) FailJs(runtime, id);
            await renderer.DisposeAsync();
        });
    }

    // Complete through Microsoft's public interop API instead of accessing private runtime fields.
    // Its wire protocol reports JSException for a lost document; callers can also use cancellation.
    private static void FailJs(JSRuntime target, long id) => DotNetDispatcher.EndInvokeJS(target,
        "[" + id.ToString(CultureInfo.InvariantCulture) + ",false," + JsonSerializer.Serialize(Disconnected, BlazorJson.Default.String) + "]");

    private void Observe(Task task)
    {
        if (!task.IsCompletedSuccessfully) _ = ObserveAsync(task);
    }

    private async Task ObserveAsync(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (JSException error) when (!Active && error.Message == Disconnected) { }
        catch (OperationCanceledException) when (!Active) { }
        catch (Exception error) { fail(error); }
    }
}
