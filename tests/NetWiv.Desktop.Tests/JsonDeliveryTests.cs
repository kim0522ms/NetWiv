using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using NetWiv.Desktop;

internal static class JsonDeliveryTests
{
    internal static void StringContract()
    {
        var standard = TestJsonContext.Default.String;
        foreach (var text in Enumerable.Range(0, 128).Select(c => "before" + (char)c + "after")
            .Concat(["", "plain", "한😀", "\uD800", "\uDC00", new string('a', 262144)]))
        {
            var expected = JsonSerializer.SerializeToUtf8Bytes(text, standard);
            using var encoded = BoundedJson.SerializePayload(text, standard, expected.Length);
            Check(encoded.Utf8.Span.SequenceEqual(expected));
            using var parsed = JsonDocument.Parse(encoded.Utf8);
            Check(BoundedJson.Deserialize(parsed.RootElement, standard) == parsed.RootElement.Deserialize(standard));
            ExpandedTests.Expect<PayloadTooLargeException>(() => BoundedJson.SerializePayload(text, standard, expected.Length - 1));
        }

        var converter = JsonMetadataServices.CreateValueInfo<string>(
            new JsonSerializerOptions { TypeInfoResolver = JsonTypeInfoResolver.Combine() }, new StringConverter());
        using var input = JsonDocument.Parse("\"hello\"");
        Check(BoundedJson.Deserialize(input.RootElement, converter) == "read:hello");
        using var written = BoundedJson.SerializePayload("hello", converter, 64);
        Check(written.Utf8.Span.SequenceEqual("\"write:hello\""u8));
        using var invalid = JsonDocument.Parse("\"\\uD800\"");
        ExpandedTests.Expect<JsonException>(() => invalid.RootElement.Deserialize(standard));
        ExpandedTests.Expect<JsonException>(() => BoundedJson.Deserialize(invalid.RootElement, standard));
    }

    internal static void Delivery()
    {
        var registry = new EndpointRegistry();
        registry.Add("echo", TestJsonContext.Default.String, TestJsonContext.Default.String,
            static (text, _, _) => ValueTask.FromResult(text));
        var permissions = new EndpointPermissions();
        permissions.AllowLocal("echo");
        var dispatcher = new QueuedUiDispatcher(() => { }, drainBudget: 1);
        var session = new DesktopSession(new DeferredBackend(), registry, permissions);
        session.Start(dispatcher, Fixture.Local);
        var host = new Host();
        var window = new DesktopWindow(session, "main", registry, permissions);
        window.Attach(host);
        var activation = window.Callbacks.CommitDocument(Fixture.Local, "한\"");
        var id = "id\n\"\\<한>";
        var message = new NativeWebMessage("{\"version\":1,\"type\":\"invoke\",\"id\":" +
            JsonSerializer.Serialize(id, TestJsonContext.Default.String) + ",\"endpoint\":\"echo\",\"args\":\"한😀\",\"epoch\":\"" +
            activation.Epoch + "\",\"capability\":\"" + activation.Capability + "\"}", Fixture.Local, NativeFrameKind.MainFrame);
        try
        {
            var nativeText = message.Json.ToCharArray();
            window.Callbacks.BorrowedMessageReceived!(nativeText, Fixture.Local, NativeFrameKind.Subframe, null);
            dispatcher.Drain();
            dispatcher.Drain();
            Check(host.Json is null && host.Script is null);
            window.Callbacks.BorrowedMessageReceived!(nativeText, Fixture.Local, NativeFrameKind.MainFrame, null);
            nativeText.AsSpan().Clear();
            dispatcher.Drain();
            dispatcher.Drain();
            Check(host.Json is not null && host.Script is null && host.Nonce == "한\"" && host.Epoch == activation.Epoch);
            Check(host.Size == Encoding.UTF8.GetByteCount(host.Json!));
            using var result = JsonDocument.Parse(host.Json!);
            Check(result.RootElement.GetProperty("id").GetString() == id && result.RootElement.GetProperty("value").GetString() == "한😀");

            host.Accept = false;
            window.Callbacks.MessageReceived(message);
            dispatcher.Drain();
            dispatcher.Drain();
            var borrowed = host.Script!;
            borrowed.ValidateTarget(host);
            ExpandedTests.Expect<ArgumentException>(() => borrowed.ValidateTarget(new Host()));
            Check(Encoding.UTF8.GetString(borrowed.Script.Span) ==
                "if(this.__NETWIV_DOCUMENT_NONCE__===\"\\uD55C\\u0022\"){this.__NETWIV_DESKTOP__?.receive(" + host.Json + ");}");
            host.Done.SetResult();
            ExpandedTests.Expect<ObjectDisposedException>(() => _ = borrowed.Script);

            host.Script = null;
            window.Callbacks.MessageReceived(message);
            dispatcher.Drain();
            window.Callbacks.InvalidateDocument();
            dispatcher.Drain();
            Check(host.Script is null && session.Failure is null);
        }
        finally { session.End(); }
    }

    internal static void QueueBudget() => CheckQueue(false);
    internal static void NativeReceipt() => CheckQueue(true);

    private static void CheckQueue(bool delayCompletion)
    {
        int calls = 0;
        var registry = new EndpointRegistry();
        registry.Add("echo", TestJsonContext.Default.String, TestJsonContext.Default.String,
            (text, _, _) => { calls++; return ValueTask.FromResult(text); });
        if (!delayCompletion) registry.SetJsonLimits("echo", responseBytes: EndpointRegistry.MaxJsonBytes);
        var permissions = new EndpointPermissions();
        permissions.AllowLocal("echo");
        var dispatcher = new QueuedUiDispatcher(() => { });
        var session = new DesktopSession(new DeferredBackend(), registry, permissions);
        session.Start(dispatcher, Fixture.Local);
        var host = new Host { DelayCompletion = delayCompletion };
        var window = new DesktopWindow(session, "main", registry, permissions);
        window.Attach(host);
        var activation = window.Callbacks.CommitDocument(Fixture.Local, "abc");
        void Invoke(int id) => window.Callbacks.MessageReceived(new NativeWebMessage(
            $$"""{"version":1,"type":"invoke","id":"{{id}}","endpoint":"echo","args":"value","epoch":"{{activation.Epoch}}","capability":"{{activation.Capability}}"}""",
            Fixture.Local, NativeFrameKind.MainFrame));
        try
        {
            if (delayCompletion)
            {
                // Report each copy immediately but withhold every task completion.
                // Repeated receipts must not grant extra slots.
                for (var i = 0; i < 512; i++) { Invoke(i); dispatcher.Drain(); }
                Check(calls == 512 && host.Control is null);
                for (var i = 512; i < 769; i++) Invoke(i);
                for (var turn = 0; turn < 10; turn++) dispatcher.Drain();
                Check(calls == 768 && host.Control?.Contains("\"busy\"", StringComparison.Ordinal) == true);
                return;
            }
            // The fifth handler cannot execute while four responses of up to 64 MiB
            // are reserved. No large allocation is needed to exercise this case.
            for (var i = 1; i <= 5; i++) Invoke(i);
            dispatcher.Drain();
            Check(calls == 4 && host.Control?.Contains("\"busy\"", StringComparison.Ordinal) == true);
            Invoke(6);
            dispatcher.Drain();
            Check(calls == 5 && session.Failure is null);
        }
        finally { host.Done.TrySetResult(); session.End(); }
    }

    private static void Check(bool ok)
    {
        if (!ok) throw new InvalidOperationException("JSON delivery contract mismatch.");
    }

    private sealed class StringConverter : JsonConverter<string>
    {
        public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => "read:" + reader.GetString();
        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
            => writer.WriteStringValue("write:" + value);
    }

    private sealed class Host : IWindowHost, IWebViewHost, IJsonDocumentHost, IGuardedUtf8DocumentHost
    {
        public IWebViewHost WebView => this;
        internal bool Accept = true;
        internal bool DelayCompletion;
        internal int Size;
        internal string? Json, Epoch, Nonce, Control;
        internal GuardedUtf8DocumentScript? Script;
        internal TaskCompletionSource Done { get; } = new();
        public bool AcceptsJson(int utf8ByteCount) { Size = utf8ByteCount; return Accept; }
        public ValueTask DeliverJsonAsync(string epoch, string documentNonce, string jsonPrefix, SerializedJson value)
        {
            Epoch = epoch;
            Nonce = documentNonce;
            Json = jsonPrefix + Encoding.UTF8.GetString(value.Utf8.Span) + "}";
            if (DelayCompletion)
            {
                value.Dispose();
                value.Delivered();
                value.Delivered();
                return new ValueTask(Done.Task);
            }
            return ValueTask.CompletedTask;
        }
        public ValueTask EvaluateDocumentAsync(GuardedUtf8DocumentScript script) { Script = script; return new(Done.Task); }
        public ValueTask EvaluateDocumentAsync(string nonce, string script) { Control = script; return ValueTask.CompletedTask; }
        public ValueTask EvaluateAsync(string script) => ValueTask.CompletedTask;
        public ValueTask NavigateAsync(Uri destination) => ValueTask.CompletedTask;
        public ValueTask CloseAsync() => ValueTask.CompletedTask;
        public ValueTask FocusAsync() => ValueTask.CompletedTask;
        public ValueTask SetTitleAsync(string title) => ValueTask.CompletedTask;
        public ValueTask ShowAsync() => ValueTask.CompletedTask;
        public ValueTask SetBoundsAsync(int width, int height) => ValueTask.CompletedTask;
    }
}
