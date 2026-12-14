using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace NetWiv.Desktop.Bindings;

public sealed partial class DesktopGuestBindings
{
    /// <summary>Deliver a typed host event to current, explicitly subscribed documents.</summary>
    public ValueTask<EventDispatchResult> EmitAsync<T>(string name, T payload, JsonTypeInfo<T> metadata,
        EventTarget? target = null, CancellationToken cancellation = default)
    {
        UiExecutionContext.RequireHostContext();
        cancellation.ThrowIfCancellationRequested();
        var request = new EventEmitRequest(name, JsonSerializer.SerializeToElement(payload, metadata), target);
        return Session.Dispatcher.InvokeAsync(() => Emit(request, null), cancellation);
    }

    private EventDispatchResult Emit(EventEmitRequest request, EndpointContext? context)
    {
        ValidateEventName(request.Name);
        if (Encoding.UTF8.GetByteCount(request.Payload.GetRawText()) > 16 * 1024)
            throw new ArgumentException("An event payload exceeds 16 KiB.");
        // This method runs in the guarded UI turn. Resolve a view's current parent here,
        // after reparent/navigation may have invalidated an earlier document context.
        var target = context is null ? request.Target ?? new EventTarget { Kind = EventTargetKind.App }
            : ResolveEventTarget(context, request.Target);
        if (context is null)
        {
            switch (target.Kind)
            {
                case EventTargetKind.App when target.WindowId is null && target.WebViewId is null: break;
                case EventTargetKind.Window when target.WindowId is not null && target.WebViewId is null:
                    _ = Session.GetWindow(target.WindowId); break;
                case EventTargetKind.WebView when target.WebViewId is not null && target.WindowId is null:
                    _ = Session.GetWebView(target.WebViewId); break;
                default: throw new ArgumentException("Specify exactly the ID required by the event target.");
            }
        }
        var item = new DesktopGuestEvent(request.Name, request.Payload.Clone(), target);
        var delivered = 0;
        foreach (var subscription in subscriptions.ToArray())
        {
            if (!Session.IsDocumentCurrent(subscription.Owner))
            {
                subscriptions.Remove(subscription); subscription.Complete(); continue;
            }
            if (subscription.Name != request.Name || subscription.Scope != target.Kind) continue;
            var matches = target.Kind switch
            {
                EventTargetKind.App => context is null || Allowed(context, subscription.Window),
                EventTargetKind.Window => subscription.Window == target.WindowId,
                EventTargetKind.WebView => subscription.View == target.WebViewId,
                _ => false
            };
            if (!matches) continue;
            // Once retires before enqueueing, independently of transport credit or reads.
            if (subscription.Once) subscriptions.Remove(subscription);
            if (subscription.Events.TryPublish(item)) delivered++;
            else subscriptions.Remove(subscription);
            if (subscription.Once) subscription.Complete();
        }
        return new(delivered);
    }

    private EventTarget ResolveEventTarget(EndpointContext context, EventTarget? request)
    {
        request ??= new() { Kind = EventTargetKind.Window };
        Defined(request.Kind);
        switch (request.Kind)
        {
            case EventTargetKind.App:
                if (request.WindowId is not null || request.WebViewId is not null)
                    throw new ArgumentException("An app event target cannot contain a window or WebView ID.");
                if (!applicationEventSources.Contains(context.WindowId))
                    throw new UnauthorizedAccessException("Application event emission requires explicit trusted opt-in.");
                return new() { Kind = EventTargetKind.App };
            case EventTargetKind.Window:
                if (request.WebViewId is not null) throw new ArgumentException("A window event target cannot contain a WebView ID.");
                return new() { Kind = EventTargetKind.Window, WindowId = Target(context, request.WindowId).Id };
            case EventTargetKind.WebView:
                if (request.WindowId is not null) throw new ArgumentException("A WebView event target cannot contain a window ID.");
                var view = Session.GetWebView(request.WebViewId ?? context.WebViewId);
                Target(context, view.Parent.Id);
                if (view.IsClosed) throw new ObjectDisposedException(nameof(DesktopWebView));
                return new() { Kind = EventTargetKind.WebView, WebViewId = view.Id };
            default: throw new ArgumentException("Unknown event target.");
        }
    }

    private static void ValidateEventName(string name)
    {
        ValidateText(name, 128);
        if (name.Length == 0) throw new ArgumentException("An event name must be nonempty.");
    }

    private sealed class EventSubscription(EndpointContext owner, EventListenRequest request)
    {
        public EndpointContext Owner { get; } = owner;
        public string Window => Owner.WindowId;
        public string View => Owner.WebViewId;
        public string Epoch => Owner.DocumentEpoch;
        public string Name { get; } = request.Name;
        public EventTargetKind Scope { get; } = request.Scope;
        public bool Once { get; } = request.Once;
        public BoundedEvents<DesktopGuestEvent> Events { get; } = new();
        public void Complete() => Events.Dispose();
    }

    internal async IAsyncEnumerable<EventStreamFrame> Listen(EventListenRequest request, EndpointContext context,
        [EnumeratorCancellation] CancellationToken token)
    {
        var subscription = await OnUi(context, token, () =>
        {
            ValidateEventName(request.Name); Defined(request.Scope);
            if (subscriptions.Count(s => s.View == context.WebViewId && s.Epoch == context.DocumentEpoch) >= 32)
                throw new InvalidOperationException("The document subscription limit was reached.");
            var value = new EventSubscription(context, request); subscriptions.Add(value); return value;
        }).ConfigureAwait(false);
        try
        {
            yield return new(EventFrameKind.Ready);
            await foreach (var item in subscription.Events.Read(token).ConfigureAwait(false))
                yield return new(EventFrameKind.Event, item);
        }
        finally
        {
            subscription.Complete();
            await Session.Dispatcher.InvokeSystemAsync(() => subscriptions.Remove(subscription)).ConfigureAwait(false);
        }
    }
}
