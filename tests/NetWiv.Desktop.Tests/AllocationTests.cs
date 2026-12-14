using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using NetWiv.Desktop;

internal static class AllocationTests
{
    internal static readonly (string Name, Action Run)[] Cases =
    [
        ("owned serialized output preserves JSON bounds and exact decoded values", Serialization),
        ("plain JSON string optimization preserves converters, escaping and errors", JsonDeliveryTests.StringContract),
        ("JSON replies respect exact host, UTF8 lifetime and stale documents", JsonDeliveryTests.Delivery),
        ("large JSON responses reserve the bounded queue before endpoint execution", JsonDeliveryTests.QueueBudget),
        ("copied replies release admission before delayed worker continuations", JsonDeliveryTests.NativeReceipt),
        ("serialization failures and iterator disposal release output ownership", OutputOwnership),
        ("guarded fast evaluation binds exact host and preserves safe fallback", GuardedEvaluation),
        ("response strings survive subsequent serialization buffer reuse", ImmutableDelivery),
        ("canonical upload decoding matches strict roundtrip without reencoding", CanonicalUpload)
    ];

    private static void Serialization()
    {
        foreach (var text in new[] { "", "quote\" slash\\ line\n <>& \u2028 \u2029 한 😀", new string('a', 262144) })
        {
            using var output = BoundedJson.SerializePayload(text, TestJsonContext.Default.String, 1024 * 1024);
            using var document = JsonDocument.Parse(output.Utf8);
            Check(document.RootElement.GetString() == text && output.CharacterCount == Encoding.UTF8.GetCharCount(output.Utf8.Span));
        }
        using var exact = BoundedJson.SerializePayload(new string('a', 4094), TestJsonContext.Default.String, 4096);
        Check(exact.Utf8.Length == 4096);
        Throws<PayloadTooLargeException>(() => BoundedJson.SerializePayload(new string('a', 4095), TestJsonContext.Default.String, 4096));
        foreach (var invalid in new[] { "[", "1 2", "{\"x\":NaN}", new string('[', 65) + "0" + new string(']', 65) })
            Throws<JsonException>(() => BoundedJson.SerializePayload(new RawOutput(invalid), AllocationJson.Default.RawOutput, 4096));
        using var valid = BoundedJson.SerializePayload(new RawOutput("{\"quoted\":\"<>&\",\"n\":1.25e2}"), AllocationJson.Default.RawOutput, 4096);
        using var parsed = JsonDocument.Parse(valid.Utf8);
        Check(parsed.RootElement.GetProperty("quoted").GetString() == "<>&" && parsed.RootElement.GetProperty("n").GetDouble() == 125);
        foreach (var invalid in new[] { "\"\\uD800\"", "\"\\uDC00\"", "{\"\\uD800\":1}", "{\"\\uDC00\":1}", "\"\\uD800\\n\"" })
        {
            // Compare with the former DOM output path, including property-name validation.
            using var old = JsonDocument.Parse(invalid);
            Throws<InvalidOperationException>(() =>
            {
                using var writer = new Utf8JsonWriter(new System.Buffers.ArrayBufferWriter<byte>());
                old.RootElement.WriteTo(writer);
            });
            Throws<InvalidOperationException>(() => BoundedJson.SerializePayload(new RawOutput(invalid), AllocationJson.Default.RawOutput, 4096));
        }
        using var escaped = BoundedJson.SerializePayload(new RawOutput("[\"\\uD83D\\uDE00\",\"\\\\uD800\",\"\\u0041\"]"), AllocationJson.Default.RawOutput, 4096);
        using var escapedDocument = JsonDocument.Parse(escaped.Utf8);
        Check(escapedDocument.RootElement[0].GetString() == "😀" && escapedDocument.RootElement[1].GetString() == "\\uD800" && escapedDocument.RootElement[2].GetString() == "A");
    }

    private static void OutputOwnership()
    {
        var output = BoundedJson.SerializePayload("secret", TestJsonContext.Default.String, 1024);
        output.Dispose(); output.Dispose();
        Throws<ObjectDisposedException>(() => _ = output.Utf8);
        var registry = new EndpointRegistry();
        var disposed = false;
        async IAsyncEnumerable<string> Items([EnumeratorCancellation] CancellationToken cancellation = default)
        {
            try { yield return "first"; await Task.Yield(); cancellation.ThrowIfCancellationRequested(); yield return "second"; }
            finally { disposed = true; }
        }
        registry.AddStream("items", TestJsonContext.Default.String, TestJsonContext.Default.String,
            (string _, EndpointContext _, CancellationToken token) => Items(token));
        Check(registry.TryGet("items", out var endpoint));
        using var args = JsonDocument.Parse("\"args\"");
        var iterator = endpoint.Items!(args.RootElement, null, new("w", Fixture.Local, "epoch"), default).GetAsyncEnumerator();
        Check(iterator.MoveNextAsync().AsTask().GetAwaiter().GetResult());
        var first = iterator.Current;
        iterator.DisposeAsync().AsTask().GetAwaiter().GetResult();
        Check(disposed);
        Throws<ObjectDisposedException>(() => _ = first.Utf8);
    }

    private static void GuardedEvaluation()
    {
        var first = new FallbackHost(); var second = new FallbackHost();
        const string code = "if(this.__NETWIV_DOCUMENT_NONCE__===\"native-nonce\"){this.__NETWIV_DESKTOP__?.receive({});}";
        var script = new GuardedDocumentScript(first, "native-nonce", code);
        ((IWebViewHost)first).EvaluateDocumentAsync(script).GetAwaiter().GetResult();
        Check(first.Nonce == "native-nonce" && first.Script == code);
        Throws<ArgumentException>(() => ((IWebViewHost)second).EvaluateDocumentAsync(script).GetAwaiter().GetResult());
        Check(second.Script is null);
        ((IWebViewHost)first).EvaluateDocumentAsync("raw-nonce", "arbitrary()").GetAwaiter().GetResult();
        Check(first.Nonce == "raw-nonce" && first.Script == "arbitrary()");
    }

    private static void ImmutableDelivery()
    {
        var next = "quote\" <>& 한 😀" + new string('x', 262144);
        using var fixture = new Fixture(p => p.AllowLocal("echo"), (_, _, _) => ValueTask.FromResult(next));
        fixture.Send("one"); fixture.Pump.Until(() => fixture.Host.Scripts.Count == 1);
        var saved = fixture.Host.Scripts[0];
        next = new string('y', 262144);
        fixture.Send("two"); fixture.Pump.Until(() => fixture.Host.Scripts.Count == 2);
        var start = saved.IndexOf(".receive(", StringComparison.Ordinal) + ".receive(".Length;
        using var received = JsonDocument.Parse(saved[start..^3]);
        Check(received.RootElement.GetProperty("value").GetString() == "quote\" <>& 한 😀" + new string('x', 262144));
        Check(fixture.Session.Failure is null);
    }

    private static void CanonicalUpload()
    {
        foreach (var encoded in new[] { "", "Zg==", "Zh==", "Zm8=", "Zm9=", "Zm9v", "Z g==", "Zm8=\n", "====", "A===", "AA=A", "AA==AA==", "💥==", new string('A', 65536), new string('A', 65540) })
            Compare(encoded);
        Compare("Zg==", "{\"data\":\"Zm8=\",\"data\":\"Zg==\"}");
        Compare("Zm8=", "{\"data\" : \"\\u005am8=\"}");
        Compare("Zh==", "{\"data\":\"Zg==\",\"data\":\"Zh==\"}");
        Compare("////", "{\"data\":\"\\/\\/\\/\\/\"}");
        var random = new Random(2841);
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/= \n-";
        for (var length = 1; length < 80; length++)
        {
            var bytes = new byte[length]; random.NextBytes(bytes);
            var encoded = Convert.ToBase64String(bytes); Compare(encoded);
            for (var index = 0; index < encoded.Length; index++)
            {
                var changed = encoded.ToCharArray(); changed[index] = alphabet[random.Next(alphabet.Length)];
                Compare(new string(changed));
            }
        }
        static void Compare(string encoded, string? envelope = null)
        {
            byte[]? expected = null;
            try
            {
                var decoded = Convert.FromBase64String(encoded);
                if (encoded.Length <= 65536 && decoded.Length is > 0 and <= 49152 && Convert.ToBase64String(decoded) == encoded) expected = decoded;
            }
            catch (FormatException) { }
            envelope ??= "{\"data\":" + JsonSerializer.Serialize(encoded, TestJsonContext.Default.String) + "}";
            using var document = JsonDocument.Parse(envelope);
            using var upload = new UploadBody(_ => ValueTask.CompletedTask, () => { }, default);
            Check(upload.Activate());
            var accepted = upload.Item(0, document.RootElement.GetProperty("data"), envelope);
            Check(accepted == (expected is not null));
            if (accepted)
            {
                var actual = new byte[expected!.Length + 1];
                Check(upload.ReadAsync(actual).GetAwaiter().GetResult() == expected.Length);
                Check(actual.AsSpan(0, expected.Length).SequenceEqual(expected));
            }
        }
    }

    private static void Check(bool condition) { if (!condition) throw new Exception("Allocation ownership regression."); }
    private static void Throws<T>(Action action) where T : Exception
    {
        try { action(); } catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }

    private sealed class FallbackHost : IWebViewHost
    {
        internal string? Nonce, Script;
        public ValueTask NavigateAsync(Uri destination) => ValueTask.CompletedTask;
        public ValueTask EvaluateAsync(string script) => ValueTask.CompletedTask;
        public ValueTask EvaluateDocumentAsync(string expectedDocumentNonce, string script)
        { Nonce = expectedDocumentNonce; Script = script; return ValueTask.CompletedTask; }
    }
}

[JsonConverter(typeof(RawOutputConverter))]
internal sealed record RawOutput(string Json);
internal sealed class RawOutputConverter : JsonConverter<RawOutput>
{
    public override RawOutput Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => throw new NotSupportedException();
    public override void Write(Utf8JsonWriter writer, RawOutput value, JsonSerializerOptions options) => writer.WriteRawValue(value.Json, skipInputValidation: true);
}
[JsonSerializable(typeof(RawOutput))]
internal partial class AllocationJson : JsonSerializerContext;
