using System.Diagnostics;
using System.Text.Json;
using NetWiv.Desktop;

internal static class EndpointPolicyTests
{
    internal static readonly (string Name, Action Run)[] Cases =
    [
        ("managed request policy rejects and sanitizes granted document payloads", FilterArguments),
        ("managed request policy cannot widen endpoint or native document authority", PreserveAuthority),
        ("asynchronous policy cannot release an endpoint after navigation or cancellation", RevokePendingPolicy),
        ("managed policy protects JSON binary and upload endpoints before producer activation", ProtectEveryEndpointKind),
        ("policy JSON snapshots survive caller disposal and bound transformed payloads", SnapshotAndBounds),
        ("policy registration freezes and policy failures disclose no exception details", PolicyFailure)
    ];

    private static void FilterArguments()
    {
        using var denied = new Fixture(permissions =>
        {
            permissions.AllowLocal("echo");
            permissions.RequireRequestPolicy((request, _) =>
            {
                Check(request.Endpoint == "echo" && request.Arguments.GetString() == "value"
                    && request.Context.WindowId == "main" && request.Context.Origin == Fixture.Local
                    && request.Context.DocumentEpoch.Length != 0, "Policy input must use native-owned context and endpoint identity.");
                return ValueTask.FromResult<JsonElement?>(null);
            });
        });
        denied.Send("deny");
        denied.Until(() => denied.Host.Scripts.Count == 1);
        Check(denied.Calls == 0 && denied.Host.Scripts.Single().Contains("permission_denied"), "A granted endpoint must still obey the managed filter.");

        string? observed = null;
        using var approved = new Fixture(permissions =>
        {
            permissions.AllowLocal("echo");
            permissions.RequireRequestPolicy((_, _) => ValueTask.FromResult<JsonElement?>(Json("\"sanitized\"")));
        }, (value, _, _) => { observed = value; return ValueTask.FromResult(value); });
        approved.Send("clean");
        approved.Until(() => approved.Host.Scripts.Count == 1);
        Check(observed == "sanitized" && approved.Calls == 1, "Only approved replacement arguments may reach typed deserialization and application code.");
    }

    private static void PreserveAuthority()
    {
        var policies = 0;
        EndpointRequestPolicy filter = (request, _) => { policies++; return ValueTask.FromResult<JsonElement?>(request.Arguments); };
        using var denied = new Fixture(permissions => permissions.RequireRequestPolicy(filter));
        denied.Send("no-grant");
        denied.Until(() => denied.Host.Scripts.Count == 1);
        Check(policies == 0 && denied.Calls == 0, "Policy output must not create a missing endpoint grant.");
        using var allowed = new Fixture(permissions =>
        {
            permissions.AllowLocal("echo");
            permissions.RequireRequestPolicy(filter);
        });
        allowed.Send("forged", capability: "forged");
        allowed.Send("frame", frame: NativeFrameKind.Subframe);
        allowed.Send("origin", source: new Uri("https://untrusted.invalid/"));
        allowed.Dispatcher.Drain();
        Check(policies == 0 && allowed.Calls == 0, "Native attestation must precede policy execution.");
        allowed.Activate(new Uri("https://untrusted.invalid/"));
        allowed.Send("remote");
        allowed.Until(() => allowed.Host.Scripts.Count == 1);
        Check(policies == 0 && allowed.Calls == 0, "A local policy does not extend a local grant to remote content.");
        using var explicitlyDenied = new Fixture(permissions =>
        {
            permissions.AllowLocal("echo");
            permissions.DenyLocal("echo");
            permissions.RequireRequestPolicy(filter);
        });
        explicitlyDenied.Send("denied");
        explicitlyDenied.Until(() => explicitlyDenied.Host.Scripts.Count == 1);
        Check(policies == 0 && explicitlyDenied.Calls == 0, "An explicit deny cannot be overridden by policy.");
    }

    private static void RevokePendingPolicy()
    {
        foreach (var navigate in new[] { false, true })
        {
            var decision = new TaskCompletionSource<JsonElement?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var entered = false;
            using var fixture = new Fixture(permissions =>
            {
                permissions.AllowLocal("echo");
                permissions.RequireRequestPolicy((_, _) => { entered = true; return new(decision.Task); });
            });
            fixture.Send("pending");
            fixture.Until(() => entered);
            if (navigate) fixture.Activate(Fixture.Local);
            else fixture.Send("pending", "cancel");
            decision.SetResult(Json("\"approved-late\""));
            fixture.PumpFor(TimeSpan.FromMilliseconds(30));
            Check(fixture.Calls == 0 && fixture.Session.Failure is null, "A late policy decision must not revive revoked request authority.");
            if (!navigate)
            {
                fixture.Until(() => fixture.Host.Scripts.Count == 1);
                Check(fixture.Host.Scripts.Single().Contains("cancelled"), "Explicit cancellation must settle a suspended policy request.");
            }
        }

        var approve = new TaskCompletionSource<JsonElement?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var policyEntered = false;
        Fixture? active = null;
        using (active = new Fixture(permissions =>
        {
            permissions.AllowLocal("echo");
            permissions.RequireRequestPolicy((_, _) => { policyEntered = true; return new(approve.Task); });
        }, (value, _, _) =>
        {
            Check(active!.Dispatcher.CheckAccess(), "An asynchronous policy must preserve the endpoint's initial UI-thread execution.");
            return ValueTask.FromResult(value);
        }))
        {
            active.Send("approved");
            active.Until(() => policyEntered);
            approve.SetResult(Json("\"approved\""));
            active.Until(() => active.Host.Scripts.Count == 1);
            Check(active.Calls == 1, "A current asynchronous approval must dispatch once.");
        }
    }

    private static void ProtectEveryEndpointKind()
    {
        foreach (var kind in new[] { "invoke", "items", "binary", "upload" })
        {
            using var fixture = new PolicyFixture(kind);
            fixture.Send();
            fixture.Until(() => fixture.Host.Evaluations.Any(script => script.Contains("permission_denied", StringComparison.Ordinal)));
            Check(fixture.Policies == 1 && fixture.Calls == 0, "Every endpoint kind must require the same managed policy.");
            Check(!fixture.Host.Evaluations.Any(script => script.Contains("upload-ready", StringComparison.Ordinal)
                || script.Contains("stream-item", StringComparison.Ordinal)), "Denied producers and upload credit must never activate.");
        }
    }

    private static void SnapshotAndBounds()
    {
        var original = JsonDocument.Parse("{\"message\":\"original\"}");
        var output = JsonDocument.Parse("{\"message\":\"approved\"}");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        JsonElement retained = default;
        var permissions = new EndpointPermissions();
        permissions.RequireRequestPolicy(async (request, _) =>
        {
            retained = request.Arguments;
            await release.Task.ConfigureAwait(false);
            Check(request.Arguments.GetProperty("message").GetString() == "original", "Policy inputs must outlive the incoming parse buffer.");
            return output.RootElement;
        });
        var pending = permissions.ApplyRequestPolicyAsync("probe", original.RootElement, Context(), default).AsTask();
        original.Dispose();
        release.SetResult();
        var approved = pending.GetAwaiter().GetResult();
        output.Dispose();
        Check(retained.GetProperty("message").GetString() == "original" && approved.GetProperty("message").GetString() == "approved",
            "Retained input and returned output require independent JSON lifetimes.");

        foreach (var value in new[]
        {
            default, Json("\"" + new string('x', 1024 * 1024) + "\""), DeepJson(),
            // The logical string fits; escaping its quotes expands beyond the serialized-byte limit.
            Json("\"" + string.Concat(Enumerable.Repeat("\\\"", 200_000)) + "\"")
        })
        {
            var bounded = new EndpointPermissions();
            bounded.RequireRequestPolicy((_, _) => ValueTask.FromResult<JsonElement?>(value));
            Throws<EndpointRequestDeniedException>(() => bounded.ApplyRequestPolicyAsync("probe", Json("null"), Context(), default).GetAwaiter().GetResult());
        }
        using var disposed = JsonDocument.Parse("{}");
        var invalidOutput = disposed.RootElement;
        disposed.Dispose();
        var invalid = new EndpointPermissions();
        invalid.RequireRequestPolicy((_, _) => ValueTask.FromResult<JsonElement?>(invalidOutput));
        Throws<EndpointRequestDeniedException>(() => invalid.ApplyRequestPolicyAsync("probe", Json("null"), Context(), default).GetAwaiter().GetResult());
        var allowNull = new EndpointPermissions();
        allowNull.RequireRequestPolicy((_, _) => ValueTask.FromResult<JsonElement?>(Json("null")));
        Check(allowNull.ApplyRequestPolicyAsync("probe", Json("null"), Context(), default).Result.ValueKind == JsonValueKind.Null,
            "A JSON null argument is distinct from policy denial.");
    }

    private static void PolicyFailure()
    {
        using var fixture = new Fixture(permissions =>
        {
            permissions.AllowLocal("echo");
            permissions.RequireRequestPolicy((_, _) => throw new InvalidOperationException("private policy information"));
        });
        fixture.Send("fault");
        fixture.Until(() => fixture.Host.Scripts.Count == 1);
        Check(fixture.Calls == 0 && fixture.Host.Scripts.Single().Contains("permission_denied")
            && !fixture.Host.Scripts.Single().Contains("private policy information"), "Policy exceptions must deny without exposing details.");
        var permissions = new EndpointPermissions();
        EndpointRequestPolicy policy = (request, _) => ValueTask.FromResult<JsonElement?>(request.Arguments);
        permissions.RequireRequestPolicy(policy);
        Throws<InvalidOperationException>(() => permissions.RequireRequestPolicy(policy));
        permissions.Freeze();
        Throws<InvalidOperationException>(() => permissions.RequireRequestPolicy(policy));
    }

    private static JsonElement Json(string text) { using var document = JsonDocument.Parse(text); return document.RootElement.Clone(); }
    private static JsonElement DeepJson()
    {
        using var document = JsonDocument.Parse(new string('[', 70) + "0" + new string(']', 70), new JsonDocumentOptions { MaxDepth = 100 });
        return document.RootElement.Clone();
    }
    private static EndpointContext Context() => new("main", Fixture.Local, "epoch");
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static void Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }

    private sealed class PolicyFixture : IDisposable
    {
        private readonly string kind;
        private readonly QueuedUiDispatcher ui = new(() => { });
        private readonly DesktopSession session;
        private readonly DesktopWindow window;
        private readonly DocumentActivation activation;
        internal readonly FakeHost Host = new();
        internal int Calls;
        internal int Policies;
        internal PolicyFixture(string kind)
        {
            this.kind = kind;
            var endpoints = new EndpointRegistry();
            if (kind == "invoke") endpoints.Add("probe", TestJsonContext.Default.String, TestJsonContext.Default.String,
                (string value, EndpointContext _, CancellationToken _) => { Calls++; return ValueTask.FromResult(value); });
            else if (kind == "items") endpoints.AddStream("probe", TestJsonContext.Default.String, TestJsonContext.Default.String,
                (string _, EndpointContext _, CancellationToken _) => { Calls++; return Empty(); });
            else if (kind == "binary") endpoints.AddBinary("probe", TestJsonContext.Default.String,
                (string _, EndpointContext _, CancellationToken _) => { Calls++; return ValueTask.FromResult<Stream>(new MemoryStream()); });
            else endpoints.AddUpload("probe", TestJsonContext.Default.String, TestJsonContext.Default.String,
                (string value, Stream _, EndpointContext _, CancellationToken _) => { Calls++; return ValueTask.FromResult(value); });
            var permissions = new EndpointPermissions();
            permissions.AllowLocal("probe");
            permissions.RequireRequestPolicy((_, _) => { Interlocked.Increment(ref Policies); return ValueTask.FromResult<JsonElement?>(null); });
            session = new DesktopSession(new DeferredBackend(), endpoints, permissions);
            session.Start(ui, Fixture.Local);
            window = new DesktopWindow(session, "main", endpoints, permissions);
            window.Attach(Host);
            activation = window.Callbacks.CommitDocument(Fixture.Local, "policy-nonce");
        }
        internal void Send()
        {
            var type = kind is "items" or "binary" ? "stream" : kind;
            var json = "{\"version\":1,\"type\":\"" + type + "\",\"id\":\"request\",\"endpoint\":\"probe\",\"args\":\"untrusted\",\"credits\":1,\"epoch\":\""
                + activation.Epoch + "\",\"capability\":\"" + activation.Capability + "\"}";
            window.Callbacks.MessageReceived(new(json, Fixture.Local, NativeFrameKind.MainFrame));
        }
        internal void Until(Func<bool> completed)
        {
            var timeout = Stopwatch.StartNew();
            while (!completed() && timeout.Elapsed < TimeSpan.FromSeconds(5)) { ui.Drain(); Thread.Sleep(1); }
            Check(completed(), "Policy fixture timed out.");
        }
        public void Dispose() { window.Invalidate(); session.End(); }
        private static async IAsyncEnumerable<string> Empty() { await Task.CompletedTask; yield break; }
    }
}
