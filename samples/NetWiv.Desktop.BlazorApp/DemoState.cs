using System.Threading.Channels;
using Microsoft.JSInterop;

namespace NetWiv.Desktop.BlazorApp;

public sealed class DemoState(bool smoke)
{
    public bool Smoke { get; } = smoke;
    public List<PageLifetime> Pages { get; } = [];
    internal Channel<(string Value, PageLifetime Scope)> Tools { get; } = Channel.CreateBounded<(string, PageLifetime)>(8);
    private int total;
    internal int Total => Volatile.Read(ref total);
    internal event Action<PageLifetime>? Changed;
    internal void Increment(PageLifetime source)
    {
        Interlocked.Increment(ref total);
        Changed?.Invoke(source);
    }
    public TaskCompletionSource First { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Second { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Recreated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource ChildDenied { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    [JSInvokable]
    public void Complete(string result)
    {
        if (result == "first" && Pages.Count == 3) Recreated.TrySetResult();
        else if (result == "first") First.TrySetResult();
        else if (result == "second") Second.TrySetResult();
        else
        {
            var failure = new InvalidOperationException("Browser assertion: " + result);
            First.TrySetException(failure);
            Second.TrySetException(failure);
            Recreated.TrySetException(failure);
            Tools.Writer.TryComplete(failure);
        }
    }
}

public sealed class PageLifetime : IAsyncDisposable
{
    public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource PendingDisconnected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ValueTask DisposeAsync() { Disposed.TrySetResult(); return ValueTask.CompletedTask; }
}
