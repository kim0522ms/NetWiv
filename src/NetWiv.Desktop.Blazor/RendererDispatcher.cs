using Microsoft.AspNetCore.Components;

namespace NetWiv.Desktop.Blazor;

// Microsoft's renderer serializes its own work. Native navigation uses DesktopWindow's dispatcher.
internal sealed class RendererDispatcher(Action<Task> observe) : Dispatcher
{
    private readonly Dispatcher inner = CreateDefault();
    public override bool CheckAccess() => inner.CheckAccess();
    public override Task InvokeAsync(Action workItem) => Track(inner.InvokeAsync(workItem));
    public override Task InvokeAsync(Func<Task> workItem) => Track(inner.InvokeAsync(workItem));
    public override Task<T> InvokeAsync<T>(Func<T> workItem) => Track(inner.InvokeAsync(workItem));
    public override Task<T> InvokeAsync<T>(Func<Task<T>> workItem) => Track(inner.InvokeAsync(workItem));
    private TTask Track<TTask>(TTask task) where TTask : Task { observe(task); return task; }
}
