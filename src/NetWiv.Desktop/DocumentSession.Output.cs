namespace NetWiv.Desktop;

internal sealed partial class DocumentSession
{
    private async Task SendResultAsync(Request request, SerializedJson? value, string? error)
    {
        string script;
        try
        {
            script = error is null
                ? PayloadScript(request.DeliveryPrefix + "{\"type\":\"result\",\"version\":1," + request.JsonIdentity + ",\"ok\":true,\"value\":", value)
                : request.DeliveryPrefix + Result(request.Id, request.Epoch, null, error) + ");}";
        }
        finally { value?.Dispose(); }
        await SendScriptAsync(request.Epoch, request.DocumentNonce, script).ConfigureAwait(false);
    }

    private static string PayloadScript(string prefix, SerializedJson? value)
    {
        const string suffix = "});}";
        if (value is null) return prefix + "null" + suffix;
        return string.Create(prefix.Length + value.CharacterCount + suffix.Length, (prefix, value), static (destination, state) =>
        {
            state.prefix.AsSpan().CopyTo(destination);
            var copied = BoundedJson.Utf8.GetChars(state.value.Utf8.Span, destination[state.prefix.Length..]);
            suffix.AsSpan().CopyTo(destination[(state.prefix.Length + copied)..]);
        });
    }

    private static int SequenceCharacters(long sequence)
    {
        var count = 1;
        while (sequence >= 10) { sequence /= 10; count++; }
        return count;
    }
}
