using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using NetWiv.Desktop;
using NetWiv.Desktop.Extensions;
using NetWiv.Desktop.Generated;

[assembly: EventPayload("progress", typeof(ProgressPayload))]

var backend = new TestBackend();
var builder = DesktopApplication.CreateBuilder(backend);
using var services = new ServiceCollection().AddScoped<ScopedCommands>().AddScoped<LargeCommands>().BuildServiceProvider(validateScopes: true);
await LargeCommands.Verify(services.GetRequiredService<IServiceScopeFactory>());
DesktopEndpoints.Register(builder.Endpoints, services.GetRequiredService<IServiceScopeFactory>());
LargeCommands.Configure(builder.Endpoints);
foreach (var id in new[] { "large.echo", "large.binary", "large.items" })
    builder.Permissions.AllowLocal(id);
foreach (var name in new[] { "scoped.sum", "scoped.clear", "scoped.fail", "scoped.wait", "notify", "no-result", "scoped.echo", "scoped.pieces" })
    builder.Permissions.AllowBackend("relay", name);
var progress = JsonSerializer.Serialize(new ProgressPayload(1, 2), DesktopEndpoints.EventMetadata<ProgressPayload>("progress"));
Check(progress == """{"completed":1,"total":2}""", "Typed event metadata must match the frontend wire contract.");
try { DesktopEndpoints.EventMetadata<int>("progress"); throw new Exception("Wrong event type admitted."); }
catch (ArgumentException) { }
ManualContracts.Register(builder.Endpoints);
var plugins = new DesktopPluginRegistry();
DesktopPlugins.Register(plugins);
plugins.Install(builder);
Check(SamplePlugin.Registered, "Generated plugin hooks must preserve explicit plugin construction.");
foreach (var id in new[] { "echo", "task", "value-task", "nullable", "wait", "stream", "binary", "upload", "body", "body-only", "field-dto", "record-dto", "dictionary", "manual-polymorphic", "manual-converter", "manual-constructor",
    "generic-tagged", "tagged-interface", "tagged", "tagged-unregistered", "tagged-direct" }) builder.Permissions.AllowLocal(id);
PolicyScenarios.Permit(builder.Permissions);
StandardWireScenarios.Permit(builder.Permissions);
ModernWireScenarios.Permit(builder.Permissions);
ReadOnlyScenarios.Permit(builder.Permissions);
PresetScenarios.Permit(builder.Permissions);
builder.Permissions.AllowBackend("relay", "task");
builder.Permissions.AllowBackend("relay", "binary");
builder.Permissions.AllowBackend("relay", "integer-keys");
builder.Permissions.AllowBackend("relay", "sample.document");
using var application = builder.Build();
application.Run(async session =>
{
    var relay = session.CreateInvokeAuthorization("relay");
    await ScopedCommands.Verify(session, relay);
    using var input = JsonDocument.Parse("[41,true]");
    var result = await session.InvokeAsync(relay, "task", input.RootElement[0]);
    Check(result.GetInt32() == 42, "Generated backend JSON dispatch.");
    using var keyed = JsonDocument.Parse("""{"18446744073709551615":{"-9223372036854775808":"exact"}}""");
    var echoed = await session.InvokeAsync(relay, "integer-keys", keyed.RootElement);
    Check(echoed.GetRawText() == keyed.RootElement.GetRawText(), "Integer dictionary keys lost precision.");
    foreach (var invalid in new[] { """{"18446744073709551616":{}}""", """{"1":{},"01":{}}""", """{"abc":{}}""" })
    {
        using var bad = JsonDocument.Parse(invalid);
        try { await session.InvokeAsync(relay, "integer-keys", bad.RootElement); throw new Exception("Invalid integer key accepted."); }
        catch (JsonException) { }
    }
    try
    {
        await session.InvokeAsync(relay, "sample.document", input.RootElement[0]);
        throw new Exception("A backend grant exposed a document plugin.");
    }
    catch (UnauthorizedAccessException) { }
    try
    {
        await session.InvokeAsync(relay, "binary", input.RootElement[1]);
        throw new Exception("JSON dispatch accepted a binary endpoint.");
    }
    catch (NotSupportedException) { }
    using var bytes = new MemoryStream();
    await session.InvokeBinaryAsync(relay, "binary", input.RootElement[1], bytes);
    Check(bytes.CanWrite && bytes.ToArray().SequenceEqual(new byte[] { 1, 2, 3 }) && SampleEndpoints.BinaryDisposed,
        "Backend binary ownership.");
    SampleEndpoints.BinaryDisposed = false;
    await session.CreateWindowAsync(new WindowOptions());
    backend.Send("echo", "echo", """
        {"id":"9223372036854775807","unsigned":"18446744073709551615","optional":null,"state":"Ready","values":[1,2],"label":"hello","amount":"1234567890123456789.12"}
        """);
    backend.Send("large-ok", "large.echo", "{\"text\":\"" + new string('a', 1048576) + "\"}");
    backend.Send("large-fail", "large.echo", "{\"text\":\"" + new string('a', 1048577) + "\"}");
    backend.Send("large-bin", "large.binary", """{"size":8}""", "stream");
    backend.Send("large-items", "large.items", "{}", "stream");
    backend.Send("task", "task", "41");
    backend.Send("value-task", "value-task", "true");
    backend.Send("nullable", "nullable", "null");
    backend.Send("bad-number", "echo", """
        {"id":9223372036854775807,"unsigned":"1","optional":null,"state":"Ready","values":[],"label":"x","amount":"1"}
        """);
    backend.Send("bad-missing", "echo", "{}");
    backend.Send("bad-enum", "echo", """
        {"id":"1","unsigned":"1","optional":null,"state":"Unknown","values":[],"label":"x","amount":"1"}
        """);
    backend.Send("bad-null", "echo", """
        {"id":"1","unsigned":"1","optional":null,"state":"Ready","values":[],"label":null,"amount":"1"}
        """);
    backend.Send("wait", "wait", "true");
    backend.Send("stream", "stream", "true", type: "stream");
    backend.Send("binary", "binary", "true", type: "stream");
    backend.Send("body", "body", "7", type: "upload");
    backend.Send("body-only", "body-only", "{}", type: "upload");
    backend.Send("body-json", "body-only", "{}");
    backend.Send("upload", "upload", "true", type: "upload");
    backend.Send("field-dto", "field-dto", """
        {"title":"inherited","wire-map":{"__proto__":"9223372036854775807","constructor":null,"toString":"-9223372036854775808","A":"1","a":"2"},"count":7,"baseField":"9223372036854775807"}
        """);
    backend.Send("record-dto", "record-dto", """{"count":2,"revision":"9223372036854775807"}""");
    backend.Send("dictionary", "dictionary", """{"__proto__":["9223372036854775807",null],"constructor":[],"A":["1"],"a":["2"]}""");
    backend.Send("bad-dictionary", "dictionary", """{"duplicate":["1"],"duplicate":["2"]}""");
    backend.Send("manual-polymorphic", "manual-polymorphic", """{"kind":"text","text":"explicit-metadata"}""");
    backend.Send("manual-converter", "manual-converter", "\"encoded:7\"");
    backend.Send("manual-constructor-empty", "manual-constructor", "{}");
    backend.Send("manual-constructor-value", "manual-constructor", "{\"constructor\":8}");
    backend.Send("manual-constructor-invalid", "manual-constructor", "{\"constructor\":\"bad\"}");
    backend.Send("generic-tagged", "generic-tagged", """
        {"value":{"text":"nested","next":{"kind":1,"count":"9223372036854775807","note":null},"note":"outer","kind":"1"},"items":[null,{"kind":1,"count":"-7","note":null}]}
        """);
    backend.Send("tagged-interface", "tagged-interface", """{"$type":-1,"value":"9223372036854775807"}""");
    backend.Send("bad-tag-missing", "tagged", """{"count":"1","note":null}""");
    backend.Send("bad-tag-unknown", "tagged", """{"kind":"unknown","count":"1","note":null}""");
    backend.Send("bad-tag-shape", "tagged", """{"kind":null,"count":"1","note":null}""");
    backend.Send("bad-tag-duplicate", "tagged", """{"kind":1,"kind":1,"count":"1","note":null}""");
    backend.Send("bad-tag-member", "tagged", """{"kind":1,"count":"1","note":null,"extra":0}""");
    backend.Send("bad-tag-null", "tagged", "null");
    backend.Send("tagged-unregistered", "tagged-unregistered", "true");
    backend.Send("tagged-direct", "tagged-direct", """{"count":"7","note":null}""");
    backend.Send("bad-tag-direct", "tagged-direct", """{"kind":1,"count":"7","note":null}""");
    PolicyScenarios.Enqueue((id, endpoint, arguments) => backend.Send(id, endpoint, arguments));
    StandardWireScenarios.Enqueue((id, endpoint, arguments) => backend.Send(id, endpoint, arguments));
    ModernWireScenarios.Enqueue((id, endpoint, arguments) => backend.Send(id, endpoint, arguments));
    ReadOnlyScenarios.Enqueue((id, endpoint, arguments) => backend.Send(id, endpoint, arguments));
    PresetScenarios.Enqueue((id, endpoint, arguments) => backend.Send(id, endpoint, arguments));
});
Check(backend.Results.Count == 35 + PolicyScenarios.Results + StandardWireScenarios.Results + ModernWireScenarios.Results + ReadOnlyScenarios.Results + PresetScenarios.Results, "All generated invocations must complete: " + backend.Results.Count);
LargeCommands.VerifyClosed();
Check(ResultValue("large-ok").GetString()?.Length == 1048576, "Document large JSON boundary.");
Check(backend.Results.Any(s => s.Contains("\"id\":\"large-fail\"") && s.Contains("message_too_large")), "Document input limit.");
var echo = backend.Results.Single(s => s.Contains("\"id\":\"echo\"", StringComparison.Ordinal));
Check(echo.Contains("\"id\":\"9223372036854775807\"", StringComparison.Ordinal) &&
    echo.Contains("\"unsigned\":\"18446744073709551615\"", StringComparison.Ordinal) &&
    echo.Contains("\"amount\":\"1234567890123456789.12\"", StringComparison.Ordinal) &&
    echo.Contains("\"state\":\"Ready\"", StringComparison.Ordinal) && echo.Contains("\"optional\":null", StringComparison.Ordinal),
    "Generated codecs must preserve integer/decimal precision, enum names, property names and nullability: " + echo);
foreach (var id in new[] { "bad-number", "bad-missing", "bad-enum", "bad-null", "wait" })
    Check(backend.Results.Single(s => s.Contains("\"id\":\"" + id + "\"", StringComparison.Ordinal)).Contains("\"error\":", StringComparison.Ordinal),
        "Invalid arguments and cancellation must fail.");
Check(backend.Results.Single(s => s.Contains("\"id\":\"task\"", StringComparison.Ordinal)).Contains("\"value\":42", StringComparison.Ordinal), "Task result.");
Check(backend.Results.Single(s => s.Contains("\"id\":\"nullable\"", StringComparison.Ordinal)).Contains("\"value\":null", StringComparison.Ordinal), "Nullable result.");
Check(backend.StreamMessages.Count == 10 && backend.StreamMessages.Count(s => s.Contains("\"ok\":true", StringComparison.Ordinal)) == 4,
    "Generated stream and binary endpoints must reach EOF.");
Check(backend.StreamMessages.Any(s => s.Contains("\"value\":\"9223372036854775807\"", StringComparison.Ordinal)), "Stream item codec.");
Check(backend.StreamMessages.Any(s => s.Contains("\"data\":\"AQID\"", StringComparison.Ordinal)) && SampleEndpoints.BinaryDisposed, "Binary transfer and ownership.");
Check(backend.Results.Single(s => s.Contains("\"id\":\"upload\"", StringComparison.Ordinal)).Contains("\"value\":\"3\"", StringComparison.Ordinal), "Borrowed upload stream and exact typed result.");
Check(ResultValue("body").GetInt32() == 10 && ResultValue("body-only").GetInt32() == 3, "Binary body delivery.");
Check(backend.Results.Any(s => s.Contains("\"id\":\"body-json\"") && s.Contains("invalid_endpoint_kind")), "A body command accepted plain JSON.");
var fields = ResultValue("field-dto");
Check(fields.GetProperty("title").GetString() == "inherited" && fields.GetProperty("baseField").GetString() == long.MaxValue.ToString() &&
    fields.GetProperty("count").GetInt32() == 7 && !fields.TryGetProperty("name", out _) && !fields.TryGetProperty("ignored", out _) && !fields.TryGetProperty("notIncluded", out _),
    "Inherited/override and included-field runtime shape must match the generated TypeScript contract.");
var map = fields.GetProperty("wire-map");
Check(map.GetProperty("__proto__").GetString() == long.MaxValue.ToString() && map.GetProperty("constructor").ValueKind == JsonValueKind.Null &&
    map.GetProperty("A").GetString() == "1" && map.GetProperty("a").GetString() == "2", "Dictionary key identity and exact nullable values.");
Check(ResultValue("record-dto").GetProperty("revision").GetString() == long.MaxValue.ToString(), "Inherited record constructor binding.");
Check(ResultValue("dictionary").GetProperty("__proto__")[0].GetString() == long.MaxValue.ToString(), "Dictionary interfaces and nested nullable collections.");
Check(backend.Results.Single(s => s.Contains("\"id\":\"bad-dictionary\"", StringComparison.Ordinal)).Contains("\"code\":\"invalid_arguments\"", StringComparison.Ordinal), "Duplicate dictionary keys must be rejected.");
var manualPolymorphic = ResultValue("manual-polymorphic");
var manualEncoded = ResultValue("manual-converter");
Check(manualPolymorphic.GetProperty("kind").GetString() == "text" && manualPolymorphic.GetProperty("text").GetString() == "explicit-metadata",
    "Manually registered source-generated polymorphic metadata remains available as an explicit alternative.");
Check(manualEncoded.GetString() == "encoded:7", "Manually registered static converters preserve their explicitly declared wire shape.");
foreach (var (id,json) in new[]{("manual-constructor-empty","{}"),("manual-constructor-value","{\"constructor\":8}")})
{
    var expected=JsonSerializer.SerializeToElement(JsonSerializer.Deserialize(json,ManualJsonContext.Default.ManualConstructorProperty)!,ManualJsonContext.Default.ManualConstructorProperty);
    Check(ResultValue(id).GetRawText()==expected.GetRawText(),"Manual constructor metadata must preserve the exact wire key and absent default.");
}
try { JsonSerializer.Deserialize("{\"constructor\":\"bad\"}",ManualJsonContext.Default.ManualConstructorProperty); throw new Exception("Manual constructor oracle accepted an invalid number."); }
catch (JsonException) { }
Check(backend.Results.Single(s=>s.Contains("\"id\":\"manual-constructor-invalid\"",StringComparison.Ordinal)).Contains("\"code\":\"invalid_arguments\"",StringComparison.Ordinal),"Manual constructor metadata must reject an explicit wrong value.");
var generatedTagged = ResultValue("generic-tagged");
Check(generatedTagged.GetProperty("value").EnumerateObject().First().Name == "kind" &&
    generatedTagged.GetProperty("value").GetProperty("kind").GetString() == "1" &&
    generatedTagged.GetProperty("value").GetProperty("next").GetProperty("kind").GetInt32() == 1 &&
    generatedTagged.GetProperty("value").GetProperty("next").GetProperty("count").GetString() == long.MaxValue.ToString() &&
    generatedTagged.GetProperty("items")[0].ValueKind == JsonValueKind.Null,
    "Generated closed generic, recursive, inherited and nullable tagged contracts must preserve their actual JSON shape.");
var generatedInterface = ResultValue("tagged-interface");
Check(generatedInterface.GetProperty("$type").GetInt32() == -1 && generatedInterface.GetProperty("value").GetString() == long.MaxValue.ToString(),
    "Tagged interfaces may select a closed generic object variant with a signed integer discriminator.");
foreach (var id in new[] { "bad-tag-missing", "bad-tag-unknown", "bad-tag-shape", "bad-tag-duplicate", "bad-tag-member", "bad-tag-null", "bad-tag-direct" })
    Check(backend.Results.Single(s => s.Contains("\"id\":\"" + id + "\"", StringComparison.Ordinal)).Contains("\"code\":\"invalid_arguments\"", StringComparison.Ordinal),
        "Malformed tagged arguments must fail before the handler: " + id);
Check(backend.Results.Single(s => s.Contains("\"id\":\"tagged-unregistered\"", StringComparison.Ordinal)).Contains("\"error\":", StringComparison.Ordinal),
    "An undeclared runtime subtype must fail serialization rather than fall back to the root contract.");
var generatedDirect = ResultValue("tagged-direct");
Check(!generatedDirect.TryGetProperty("kind", out _) && generatedDirect.GetProperty("count").GetString() == "7",
    "A variant used directly must retain its ordinary DTO contract without inheriting a root's discriminator allowance.");
PolicyScenarios.Verify(ResultValue, id => backend.Results.Any(script => script.Contains("\"id\":\"" + id + "\"", StringComparison.Ordinal) && script.Contains("\"error\":", StringComparison.Ordinal)));
StandardWireScenarios.Verify(ResultValue, id => backend.Results.Any(script => script.Contains("\"id\":\"" + id + "\"", StringComparison.Ordinal) && script.Contains("\"error\":", StringComparison.Ordinal)));
ModernWireScenarios.Verify(ResultValue, id => backend.Results.Any(script => script.Contains("\"id\":\"" + id + "\"", StringComparison.Ordinal) && script.Contains("\"error\":", StringComparison.Ordinal)));
ReadOnlyScenarios.Verify(ResultValue);
PresetScenarios.Verify(ResultValue, id => backend.Results.Any(script => script.Contains("\"id\":\"" + id + "\"", StringComparison.Ordinal) && script.Contains("\"error\":", StringComparison.Ordinal)));
Console.WriteLine("PASS " + backend.Results.Count + " generated replies: typed dispatch, static plugins, exact codecs, inherited/generic/tagged DTOs, strict rejection, dictionaries, async/cancellation, streams and upload (reflection disabled)");
if (args is ["--print-dto-json"]) Console.WriteLine(fields.GetRawText());
if (args is ["--print-contract-fixtures"]) Console.WriteLine("{\"generated\":" + fields.GetRawText() + ",\"polymorphic\":" + manualPolymorphic.GetRawText() + ",\"encoded\":" + manualEncoded.GetRawText() + ",\"manualConstructor\":" + ResultValue("manual-constructor-empty").GetRawText() +
    ",\"generatedTagged\":" + generatedTagged.GetRawText() + ",\"generatedInterface\":" + generatedInterface.GetRawText() +
    ",\"generatedDirect\":" + generatedDirect.GetRawText() + ",\"policyCamel\":" + ResultValue("policy-empty").GetRawText() +
    ",\"policyValues\":" + ResultValue("policy-values").GetRawText() + ",\"policySnake\":" + ResultValue("policy-snake").GetRawText() +
    ",\"policyGeneric\":" + ResultValue("policy-generic-present").GetRawText() + ",\"policyReadonly\":" + ResultValue("policy-readonly").GetRawText() +
    ",\"policyDefaults\":" + ResultValue("policy-defaults").GetRawText() + ",\"policyInput\":" + PolicyScenarios.Values + ",\"standardScalars\":" + ResultValue("standard-scalars").GetRawText() +
    ",\"standardCollections\":" + ResultValue("standard-collections").GetRawText() + ",\"standardInput\":" + StandardWireScenarios.Collections + ",\"modernRenamed\":" + ResultValue("renamed").GetRawText() + ",\"readonly\":" + ReadOnlyScenarios.Fixtures(ResultValue) + ",\"presets\":" + PresetScenarios.Fixtures(ResultValue) + "}");

JsonElement ResultValue(string id)
{
    const string marker = "?.receive(";
    var script = backend.Results.Single(s => s.Contains("\"id\":\"" + id + "\"", StringComparison.Ordinal));
    var start = script.IndexOf(marker, StringComparison.Ordinal);
    using var json = JsonDocument.Parse(script[(start + marker.Length)..^3]);
    Check(json.RootElement.GetProperty("ok").GetBoolean(), "Generated consumer endpoint failed: " + id + ": " + json.RootElement.GetRawText());
    return json.RootElement.GetProperty("value").Clone();
}

static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }

internal enum SampleState { Ready, Complete }
internal sealed record ProgressPayload(int Completed, int Total);
internal sealed record SampleRequest(long Id, ulong Unsigned, string? Optional, SampleState State, int[] Values,
    [property: JsonPropertyName("label")] string Name, decimal Amount);

internal sealed class SamplePlugin(string configuredValue) : IDesktopPlugin
{
    internal static bool Registered;
    public string Id => "sample";
    public void Register(DesktopPluginRegistration registration)
    {
        if (configuredValue != "explicit-scope") throw new InvalidOperationException("Plugin configuration was lost.");
        registration.Endpoints.Add("sample.document", ManualJsonContext.Default.ManualEncoded,
            ManualJsonContext.Default.ManualEncoded, (value, _, _) => ValueTask.FromResult(value));
        Registered = true;
    }
    public ValueTask StartAsync(DesktopPluginContext context, CancellationToken cancellation) => ValueTask.CompletedTask;
    public ValueTask StopAsync(CancellationToken cancellation) => ValueTask.CompletedTask;
}

internal static class SamplePlugins
{
    [DesktopPlugin]
    internal static void Register(DesktopPluginRegistry plugins) => plugins.Add(new SamplePlugin("explicit-scope"));
}

internal static class SampleEndpoints
{
    internal static volatile bool WaitEntered;
    internal static bool BinaryDisposed;

    [DesktopEndpoint("integer-keys")]
    internal static Dictionary<ulong, Dictionary<long, string>> IntegerKeys(Dictionary<ulong, Dictionary<long, string>> args) => args;

    [DesktopEndpoint("__proto__")]
    internal static bool Prototype(bool value) => value;
    [DesktopEndpoint("constructor")]
    internal static bool Constructor(bool value) => value;
    [DesktopEndpoint("toString")]
    internal static bool String(bool value) => value;

    [DesktopEndpoint("stream")]
    internal static async IAsyncEnumerable<long> Stream(bool value) { await Task.Yield(); if (value) yield return long.MaxValue; }

    [DesktopEndpoint("binary")]
    internal static ValueTask<Stream> Binary(bool value) => ValueTask.FromResult<Stream>(new TestStream());

    [DesktopEndpoint("body")]
    internal static int Body(int offset, [Body] ReadOnlyMemory<byte> bytes) => offset + bytes.Span[2];

    [DesktopEndpoint("body-only")]
    internal static ValueTask<int> BodyOnly([Body] ReadOnlyMemory<byte> bytes) => ValueTask.FromResult(bytes.Length);

    [DesktopEndpoint("upload")]
    internal static async ValueTask<long> Upload(bool value, Stream body, CancellationToken cancellation)
    {
        if (body.CanSeek || body.CanWrite) throw new InvalidOperationException("Uploads must be nonseekable read-only streams.");
        var buffer = new byte[8];
        long count = 0;
        int read;
        while ((read = await body.ReadAsync(buffer, cancellation)) > 0) count += read;
        return count;
    }

    private sealed class TestStream() : MemoryStream([1, 2, 3])
    {
        protected override void Dispose(bool disposing) { BinaryDisposed = true; base.Dispose(disposing); }
    }
    [DesktopEndpoint("echo")]
    internal static SampleRequest Echo(SampleRequest request, EndpointContext context) =>
        context.WindowId == "main" ? request : throw new InvalidOperationException("Missing injected context.");

    [DesktopEndpoint("task")]
    internal static async Task<int> TaskEndpoint(int value, CancellationToken cancellation)
    { await Task.Yield(); cancellation.ThrowIfCancellationRequested(); return value + 1; }

    [DesktopEndpoint("value-task")]
    internal static ValueTask<bool> ValueTaskEndpoint(bool value) => ValueTask.FromResult(value);

    [DesktopEndpoint("nullable")]
    internal static string? Nullable(string? value) => value;

    [DesktopEndpoint("wait")]
    internal static async Task<bool> Wait(bool value, CancellationToken cancellation)
    { WaitEntered = true; await Task.Delay(Timeout.InfiniteTimeSpan, cancellation); return value; }
}

internal sealed class TestBackend : IDesktopBackend, IWindowHost, IWebViewHost
{
    private static readonly Uri Origin = new("https://netwiv.localhost/");
    private WebViewCallbacks callbacks = null!;
    private DocumentActivation activation = null!;
    private bool stop;
    private bool cancellationSent;
    public List<string> Results { get; } = [];
    public List<string> StreamMessages { get; } = [];
    public IWebViewHost WebView => this;
    public void Run(DesktopBackendContext context)
    {
        var dispatcher = new QueuedUiDispatcher(() => { });
        context.Start(dispatcher, Origin);
        var timeout = Stopwatch.StartNew();
        while (!stop && timeout.Elapsed < TimeSpan.FromSeconds(10))
        {
            dispatcher.Drain();
            if (!cancellationSent && SampleEndpoints.WaitEntered)
            {
                cancellationSent = true;
                callbacks.MessageReceived(new("{\"version\":1,\"type\":\"cancel\",\"id\":\"wait\",\"epoch\":\"" +
                    activation.Epoch + "\",\"capability\":\"" + activation.Capability + "\"}", Origin, NativeFrameKind.MainFrame));
            }
            if (Results.Count == 35 + PolicyScenarios.Results + StandardWireScenarios.Results + ModernWireScenarios.Results + ReadOnlyScenarios.Results + PresetScenarios.Results && StreamMessages.Count == 10) break;
            Thread.Sleep(1);
        }
        context.Stopping();
        dispatcher.Stop();
        context.Stopped();
    }
    public void Send(string id, string endpoint, string args, string type = "invoke") => callbacks.MessageReceived(new(
        "{\"version\":1,\"type\":\"" + type + "\",\"id\":\"" + id + "\",\"endpoint\":\"" + endpoint + "\",\"args\":" + args +
        ",\"credits\":32,\"epoch\":\"" + activation.Epoch + "\",\"capability\":\"" + activation.Capability + "\"}", Origin, NativeFrameKind.MainFrame));
    public ValueTask<IWindowHost> CreateWindowAsync(WindowOptions window, WebViewOptions webView, WebViewCallbacks value, CancellationToken beforeAdmission = default)
    { callbacks = value; activation = value.CommitDocument(Origin, "test-document"); return ValueTask.FromResult<IWindowHost>(this); }
    public void RequestStop() => stop = true;
    public ValueTask EvaluateAsync(string script)
    {
        if (script.Contains("\"type\":\"result\"", StringComparison.Ordinal)) Results.Add(script);
        if (script.Contains("\"type\":\"stream-", StringComparison.Ordinal)) StreamMessages.Add(script);
        var upload = script.Contains("\"id\":\"body-only\"") ? "body-only" : script.Contains("\"id\":\"body\"") ? "body" : "upload";
        if (script.Contains("\"type\":\"upload-ready\"", StringComparison.Ordinal))
            callbacks.MessageReceived(new("{\"version\":1,\"type\":\"upload-item\",\"id\":\"" + upload + "\",\"sequence\":\"0\",\"encoding\":\"base64\",\"data\":\"AQID\",\"epoch\":\"" + activation.Epoch + "\",\"capability\":\"" + activation.Capability + "\"}", Origin, NativeFrameKind.MainFrame));
        if (script.Contains("\"type\":\"upload-credit\"", StringComparison.Ordinal))
            callbacks.MessageReceived(new("{\"version\":1,\"type\":\"upload-end\",\"id\":\"" + upload + "\",\"sequence\":\"1\",\"epoch\":\"" + activation.Epoch + "\",\"capability\":\"" + activation.Capability + "\"}", Origin, NativeFrameKind.MainFrame));
        return ValueTask.CompletedTask;
    }
    public ValueTask EvaluateDocumentAsync(string expectedDocumentNonce, string script) => EvaluateAsync(script);
    public ValueTask NavigateAsync(Uri destination) => ValueTask.CompletedTask;
    public ValueTask CloseAsync() => ValueTask.CompletedTask;
    public ValueTask FocusAsync() => ValueTask.CompletedTask;
    public ValueTask SetBoundsAsync(int width, int height) => ValueTask.CompletedTask;
    public ValueTask SetTitleAsync(string title) => ValueTask.CompletedTask;
    public ValueTask ShowAsync() => ValueTask.CompletedTask;
}
