using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NetWiv;
using NetWiv.Runtime;

internal static class CommandInteropTests
{
    internal static async Task Cancellation()
    {
        var runtime = new FakeRuntime();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var other = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var app = new Builder().UseRuntime(runtime)
            .RegisterCommand("wait", async (_, _, token) =>
            {
                Interlocked.Increment(ref calls);
                entered.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, token); }
                finally { cancelled.TrySetResult(); }
                return JsonValue.Null;
            })
            .RegisterCommand("other", (_, _, _) => new(other.Task)).Build();
        app.Run();
        runtime.Context!.OnDocumentChanged!(new("main", 1, false));
        runtime.Context.OnDocumentChanged(new("second", 1, false));
        var ticket = (await Control(runtime, "prepare")).GetString()!;
        var pending = Invoke(runtime, "wait", "{}"u8.ToArray(), "application/json", ticket);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var independent = Invoke(runtime, "other", "{}"u8.ToArray(), "application/json");
        var foreign = await Control(runtime, "cancel", ticket, "second", expectError: true);
        Assert.Contains("another document", foreign.GetString()!);
        var foreignOrigin = await Control(runtime, "cancel", ticket, origin: "https://foreign.test", expectError: true);
        Assert.Contains("another document or origin", foreignOrigin.GetString()!);
        Assert.True(!cancelled.Task.IsCompleted, "Foreign cancellation reached the handler.");
        var reused = await Invoke(runtime, "wait", "{}"u8.ToArray(), "application/json", ticket);
        Assert.Equal("error", reused.Headers!["Tauri-Response"]);
        await Control(runtime, "release", ticket); // The guest may retire its callbacks before the handler stops.
        await Control(runtime, "cancel", ticket);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("error", (await pending).Headers!["Tauri-Response"]);
        Assert.True(!independent.IsCompleted, "Cancellation completed another command.");
        other.SetResult(JsonValue.From(17));
        Assert.Equal("17", GuestIpc.Body(await independent));
        await Control(runtime, "cancel", ticket); // A repeated/late cancellation is harmless.
        var early = (await Control(runtime, "prepare")).GetString()!;
        await Control(runtime, "cancel", early);
        Assert.Equal("error", (await Invoke(runtime, "wait", "{}"u8.ToArray(), "application/json", early)).Headers!["Tauri-Response"]);
        Assert.Equal(1, calls);
        var released = (await Control(runtime, "prepare")).GetString()!;
        await Control(runtime, "release", released);
        Assert.Equal("error", (await Invoke(runtime, "wait", "{}"u8.ToArray(), "application/json", released)).Headers!["Tauri-Response"]);
        var stale = (await Control(runtime, "prepare")).GetString()!;
        Assert.Contains("Unknown invocation control", (await Control(runtime, "invalid", stale, expectError: true)).GetString()!);
        runtime.Context.OnDocumentChanged(new("main", 2, false));
        Assert.Equal("error", (await Invoke(runtime, "wait", "{}"u8.ToArray(), "application/json", stale, document: 2)).Headers!["Tauri-Response"]);
        app.Handle.CancelInvocations(closeAdmission: true);
        Assert.Contains("stopped", (await Control(runtime, "prepare", webview: "second", expectError: true)).GetString()!);
    }

    internal static async Task Binary()
    {
        var runtime = new FakeRuntime();
        using var app = new Builder().UseRuntime(runtime).InvokeHandler("typed_binary_probe").Build();
        app.Run(); runtime.Context!.OnDocumentChanged!(new("main", 1, false));
        var metadata = Encoding.UTF8.GetBytes("""{"metadata":{"name":"검사 이미지 😀.png"}}""");
        var frame = new byte[4 + metadata.Length + 12 * 1024 * 1024];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)metadata.Length);
        metadata.CopyTo(frame.AsSpan(4));
        frame.AsSpan(4 + metadata.Length).Fill(173);
        var response = await Invoke(runtime, "typed_binary_probe", frame, BinaryInvocation.ContentType);
        Assert.True(response.Headers!.GetValueOrDefault("Tauri-Response") == "ok", GuestIpc.Body(response));
        Assert.Equal("12582912", GuestIpc.Body(response));
        var key = Key(runtime);
        foreach (var fallback in new[] { false, true })
        {
            var options = "{\"__netwivBinary\":true,\"customProtocolIpcBlocked\":" + (fallback ? "true" : "false") + "}";
            runtime.Context.OnMessage(new("main", new Uri("tauri://localhost"),
                "{\"cmd\":\"typed_binary_probe\",\"payload\":\"" + Convert.ToBase64String(frame) + "\",\"callback\":1,\"error\":2,\"options\":" + options +
                ",\"__NETWIV_INVOKE_KEY__\":\"" + key + "\"}", "main", 1));
            Assert.Contains("runCallback(1,12582912)", await runtime.NextScript());
        }
        foreach (var malformed in new[] { Array.Empty<byte>(), new byte[] { 255, 255, 255, 255 }, new byte[] { 2, 0, 0, 0, 91, 93 } })
            Assert.Equal(500, (await Invoke(runtime, "typed_binary_probe", malformed, BinaryInvocation.ContentType)).StatusCode);
        Assert.Equal("error", (await Invoke(runtime, "typed_binary_probe", "{}"u8.ToArray(), "application/json")).Headers!["Tauri-Response"]);
        var deniedRuntime = new FakeRuntime();
        var dispatched = false;
        using var denied = new Builder().UseRuntime(deniedRuntime).AppCommandManifest("upload")
            .RegisterCommand("upload", (_, _, _) => { dispatched = true; return ValueTask.FromResult(JsonValue.Null); }).Build();
        denied.Run();
        var deniedTicket = (await Control(deniedRuntime, "prepare")).GetString()!;
        var rejection = await Invoke(deniedRuntime, "upload", frame, BinaryInvocation.ContentType, deniedTicket);
        Assert.Equal("error", rejection.Headers!["Tauri-Response"]);
        Assert.True(!dispatched, "Binary body or cancellation ticket bypassed application permissions.");
        await Control(deniedRuntime, "release", deniedTicket);
    }

    internal static async Task IsolatedBinary()
    {
        var runtime = new FakeRuntime();
        using var app = new Builder().UseRuntime(runtime).UseEmbeddedConfig(assembly: typeof(CommandInteropTests).Assembly, resourceName: "isolation-config.json")
            .UseEmbeddedAssets(typeof(CommandInteropTests).Assembly).Window("main", "Interop", "index.html").InvokeHandler("typed_binary_probe").Build();
        app.Run(); runtime.Context!.OnDocumentChanged!(new("main", 1, false));
        var metadata = Encoding.UTF8.GetBytes("""{"metadata":{"name":"검사 이미지 😀.png"}}""");
        var frame = new byte[4 + metadata.Length + 12 * 1024 * 1024];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)metadata.Length);
        metadata.CopyTo(frame.AsSpan(4)); frame.AsSpan(4 + metadata.Length).Fill(173);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var encrypted = new byte[frame.Length + 16];
        using var cipher = new AesGcm(IsolationTests.Key(app.Handle.Isolation!), 16);
        cipher.Encrypt(nonce, frame, encrypted.AsSpan(0, frame.Length), encrypted.AsSpan(frame.Length));
        var envelope = "{\"nonce\":[" + string.Join(',', nonce) + "],\"payload\":\"" + Convert.ToBase64String(encrypted) + "\",\"contentType\":\"" + BinaryInvocation.ContentType + "\"}";
        var response = await Invoke(runtime, "typed_binary_probe", Encoding.UTF8.GetBytes(envelope), "application/json");
        Assert.True(response.Headers!.GetValueOrDefault("Tauri-Response") == "ok", GuestIpc.Body(response));
        Assert.Equal("12582912", GuestIpc.Body(response));
        foreach (var fallback in new[] { false, true })
        {
            runtime.Context.OnMessage(new("main", new Uri("tauri://localhost"),
                "{\"cmd\":\"typed_binary_probe\",\"payload\":" + envelope + ",\"callback\":1,\"error\":2,\"options\":{\"__netwivBinary\":true,\"customProtocolIpcBlocked\":" + (fallback ? "true" : "false") +
                "},\"__NETWIV_INVOKE_KEY__\":\"" + Key(runtime) + "\"}", "main", 1));
            Assert.Contains("runCallback(1,12582912)", await runtime.NextScript());
        }
        encrypted[0] ^= 1;
        var corrupt = "{\"nonce\":[" + string.Join(',', nonce) + "],\"payload\":\"" + Convert.ToBase64String(encrypted) + "\",\"contentType\":\"" + BinaryInvocation.ContentType + "\"}";
        Assert.Equal(500, (await Invoke(runtime, "typed_binary_probe", Encoding.UTF8.GetBytes(corrupt), "application/json")).StatusCode);
    }

    [Command("typed_binary_probe")]
    public static JsonElement BinaryProbe(JsonElement metadata, [Body] ReadOnlyMemory<byte> body)
    {
        Assert.Equal("검사 이미지 😀.png", metadata.GetProperty("name").GetString());
        Assert.True(body.Span.IndexOfAnyExcept((byte)173) < 0, "Binary payload bytes changed.");
        return JsonValue.From(body.Length);
    }

    private static string Key(FakeRuntime runtime)
    {
        const string marker = "headers.set('Tauri-Invoke-Key', '";
        var script = runtime.Context!.InitializationScript;
        return script.Substring(script.IndexOf(marker, StringComparison.Ordinal) + marker.Length, 64);
    }

    private static Task<AssetResponse> Invoke(FakeRuntime runtime, string command, byte[] body, string type, string? ticket = null, ulong document = 1)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Tauri-Invoke-Key"] = Key(runtime), ["Tauri-Callback"] = "1", ["Tauri-Error"] = "2",
            ["Origin"] = "tauri://localhost", ["Content-Type"] = type
        };
        if (ticket is not null) headers["NetWiv-Invocation"] = ticket;
        return runtime.Context!.InvokeProtocol!(new(new Uri("ipc://localhost/" + command), "POST", headers, body,
            WebviewLabel: "main", WindowLabel: "main", DocumentId: document)).AsTask();
    }

    private static async Task<JsonElement> Control(FakeRuntime runtime, string operation, string? ticket = null, string webview = "main", string origin = "tauri://localhost", bool expectError = false)
    {
        runtime.Context!.OnMessage(new(webview, new Uri(origin),
            "{\"callback\":1001,\"error\":1002,\"__NETWIV_CONTROL__\":{\"operation\":\"" + operation + "\",\"ticket\":" + JsonValue.From(ticket).GetRawText() +
            "},\"__NETWIV_INVOKE_KEY__\":\"" + Key(runtime) + "\"}", webview, 1));
        var script = await runtime.NextScript();
        var marker = "runCallback(" + (expectError ? "1002" : "1001") + ",";
        Assert.Contains(marker, script);
        var start = script.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
        return JsonValue.Parse(script[start..script.LastIndexOf(')')]);
    }
}
