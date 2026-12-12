using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebView;
using Microsoft.Extensions.FileProviders;

namespace NetWiv.Desktop.Blazor;

internal sealed class BlazorRenderer : WebViewManager
{
    private readonly Action<string> send;
    private readonly Uri origin;
    private readonly Func<Uri, Task> navigate;
    private readonly Action<Exception> navigationFailed;
    private readonly Func<bool> isDocumentCurrent;

    internal BlazorRenderer(IServiceProvider services, Dispatcher dispatcher, Uri origin,
        string hostPage, Action<string> send, Func<Uri, Task> navigate,
        Action<Exception> navigationFailed, Func<bool> isDocumentCurrent)
        : base(services, dispatcher, origin, new NullFileProvider(), new JSComponentConfigurationStore(), hostPage)
        => (this.send, this.origin, this.navigate, this.navigationFailed, this.isDocumentCurrent)
            = (send, origin, navigate, navigationFailed, isDocumentCurrent);

    internal void Receive(string message)
    {
        // The authenticated endpoint supplies the origin, never the guest's AttachPage fields.
        // Keep NavigationManager's base and initial URL within the same native local origin too.
        if (message.StartsWith("__bwv:", StringComparison.Ordinal))
        {
            using var parsed = JsonDocument.Parse(message.AsMemory(6));
            var array = parsed.RootElement;
            if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() == 0)
                throw new ArgumentException("Invalid Blazor message.", nameof(message));
            if (array[0].GetString() == "AttachPage")
            {
                if (array.GetArrayLength() != 3 || !Uri.TryCreate(array[1].GetString(), UriKind.Absolute, out var baseUri)
                    || baseUri != origin || !Uri.TryCreate(array[2].GetString(), UriKind.Absolute, out var startUri)
                    || !SameOrigin(origin, startUri))
                    throw new ArgumentException("A Blazor page must attach to its native local origin.", nameof(message));
            }
        }
        MessageReceived(origin, message);
    }

    protected override void NavigateCore(Uri absoluteUri)
    {
        if (!SameOrigin(origin, absoluteUri)) throw new InvalidOperationException("Blazor navigation requires the local application origin.");
        _ = NavigateObservedAsync(absoluteUri);
    }

    private async Task NavigateObservedAsync(Uri destination)
    {
        try { await navigate(destination).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!isDocumentCurrent()) { }
        catch (Exception error) { navigationFailed(error); }
    }
    protected override void SendMessage(string message) => send(message);

    internal static bool SameOrigin(Uri expected, Uri candidate) => candidate.IsAbsoluteUri && candidate.UserInfo.Length == 0
        && string.Equals(expected.Scheme, candidate.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(expected.IdnHost, candidate.IdnHost, StringComparison.OrdinalIgnoreCase) && expected.Port == candidate.Port;
}

[JsonSerializable(typeof(string))]
internal partial class BlazorJson : JsonSerializerContext;
