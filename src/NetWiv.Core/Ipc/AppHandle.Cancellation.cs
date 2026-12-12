using System.Text.Json;
using NetWiv.Runtime;

namespace NetWiv;

public sealed partial class AppHandle
{
    // Preparation is acknowledged before the guest sends its command. A cancellation
    // arriving before command admission therefore cannot be lost or cancel a future call.
    private readonly Dictionary<string, GuestCancellation> _guestCancellations = [];

    private sealed class GuestCancellation(string webview, ulong document, string origin)
    {
        internal readonly string Webview = webview;
        internal readonly ulong Document = document;
        internal readonly string Origin = origin;
        internal readonly CancellationTokenSource Source = new();
        internal bool Claimed;
        internal Task? Cancellation;
    }

    private JsonElement ControlInvocation(RuntimeMessage message, JsonElement control)
    {
        lock (_invocationGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_invocationsClosed || !IsCurrentDocument(message.WebviewLabel, message.DocumentId))
                throw new InvokeException("The originating document has been replaced or the application stopped.");
            var operation = control.GetProperty("operation").GetString();
            if (operation == "prepare")
            {
                var id = Guid.NewGuid().ToString("N");
                _guestCancellations.Add(id, new(message.WebviewLabel, message.DocumentId, message.Source.GetLeftPart(UriPartial.Authority)));
                return JsonValue.From(id);
            }
            var ticket = control.GetProperty("ticket").GetString() ?? throw new InvokeException("Missing invocation ticket.");
            if (!_guestCancellations.TryGetValue(ticket, out var entry)) return JsonValue.Null;
            RequireCancellationOwner(entry, message.WebviewLabel, message.DocumentId, message.Source);
            if (operation == "cancel") entry.Cancellation ??= CancelInvocation(entry.Source);
            else if (operation == "release")
            {
                if (!entry.Claimed) ReleaseGuestCancellation(ticket);
            }
            else throw new InvokeException("Unknown invocation control operation.");
            return JsonValue.Null;
        }
    }

    private CancellationToken ClaimGuestCancellation(string ticket, string webview, ulong document, Uri source)
    {
        lock (_invocationGate)
        {
            if (!_guestCancellations.TryGetValue(ticket, out var entry)) throw new InvokeException("Invalid invocation ticket.");
            RequireCancellationOwner(entry, webview, document, source);
            if (entry.Claimed) throw new InvokeException("Invocation ticket has already been used.");
            entry.Claimed = true;
            return entry.Source.Token;
        }
    }

    private static void RequireCancellationOwner(GuestCancellation entry, string webview, ulong document, Uri source)
    {
        if (entry.Webview != webview || entry.Document != document || entry.Origin != source.GetLeftPart(UriPartial.Authority))
            throw new InvokeException("Invocation ticket belongs to another document or origin.");
    }

    private void ReleaseGuestCancellation(string ticket)
    {
        lock (_invocationGate)
            if (_guestCancellations.Remove(ticket, out var entry)) _ = DisposeGuestCancellation(entry);
    }

    private static async Task DisposeGuestCancellation(GuestCancellation entry)
    {
        if (entry.Cancellation is { } cancellation) await cancellation.ConfigureAwait(false);
        entry.Source.Dispose();
    }

    private void ClearGuestCancellations(string? webview = null, ulong currentDocument = 0)
    {
        lock (_invocationGate)
            foreach (var pair in _guestCancellations.Where(pair => webview is null ||
                         pair.Value.Webview == webview && pair.Value.Document != currentDocument).ToArray())
            {
                _guestCancellations.Remove(pair.Key);
                pair.Value.Cancellation ??= CancelInvocation(pair.Value.Source);
                _ = DisposeGuestCancellation(pair.Value);
            }
    }
}
