using System.Text.Json;
using NetWiv.Desktop;
using static ExpandedTests;

internal static class BackendInvocationTests
{
    internal static readonly (string Name, Action Run)[] Cases =
    [
        ("backend grants are explicit, session-bound and independent of guest permissions", Grants),
        ("backend scopes snapshot selected allows and global denies before request policy", Scopes),
        ("backend invocation follows caller and session cancellation without a document lifetime", Lifetime),
        ("JSON budgets are per endpoint, frozen and enforced after request policy", Limits),
        ("standalone shutdown revokes in-flight calls and pending resources", StandaloneLifetime),
        ("backend resources follow one authorization, rollback and shutdown", Resources),
        ("backend calls reject document-only registrations and preserve handler errors", Isolation)
    ];

    private static JsonElement Json(string value) => JsonSerializer.SerializeToElement(value, TestJsonContext.Default.String);

    private static void Grants()
    {
        using var f = new Fixture(p => p.AllowBackend("relay", "echo"));
        var grant = f.Session.CreateInvokeAuthorization("relay");
        f.Send("guest");
        f.Pump.Until(() => f.Host.Scripts.Count != 0);
        ExpandedTests.Check(f.Host.Scripts.Single().Contains("permission_denied"), "Backend grant leaked to the document.");
        Expect<ArgumentException>(() => f.Session.CreateInvokeAuthorization("relay", "unknown"));
        Expect<ArgumentException>(() => f.Session.CreateInvokeAuthorization(" "));
        Expect<UnauthorizedAccessException>(() => Invoke(f.Session, f.Session.CreateInvokeAuthorization()));
        using var other = new Fixture(p =>
        {
            p.AllowLocal("echo");
            p.AllowBackend("relay", "echo");
            p.DenyBackend("excluded", "echo");
        });
        Expect<UnauthorizedAccessException>(() => Invoke(other.Session, grant));
        Expect<UnauthorizedAccessException>(() => Invoke(other.Session, other.Session.CreateInvokeAuthorization("relay")));
        using var guestOnly = new Fixture(p => p.AllowLocal("echo"));
        Expect<UnauthorizedAccessException>(() => Invoke(guestOnly.Session, guestOnly.Session.CreateInvokeAuthorization()));
        ExpandedTests.Check(f.Calls + other.Calls + guestOnly.Calls == 0, "A denied request ran.");
        using var lease = UiExecutionContext.Constrain(() => true, default);
        Expect<InvalidOperationException>(() => f.Session.CreateInvokeAuthorization("relay"));
        Expect<InvalidOperationException>(() => Invoke(f.Session, grant));
    }

    private static void Scopes()
    {
        var policyCalls = 0;
        var deny = false;
        DesktopSession? session = null;
        using var f = new Fixture(p =>
        {
            using var doc = JsonDocument.Parse("1");
            JsonElement[] scopes = [doc.RootElement];
            p.DenyLocal("echo");
            p.AllowBackend("relay", "echo", scopes);
            scopes[0] = Json("changed");
            p.AllowBackend("excluded", "echo", scopes);
            p.DenyBackendScope("excluded", "echo", Json("private"));
            p.RequireRequestPolicy((request, _) =>
            {
                policyCalls++;
                return ValueTask.FromResult<JsonElement?>(!deny && request.Context.IsBackend ? Json("approved") : null);
            });
            p.Freeze();
            Expect<InvalidOperationException>(() => p.AllowBackend("other", "echo"));
        }, (args, context, _) =>
        {
            ExpandedTests.Check(context.IsBackend && context.Origin == new Uri("netwiv://backend") &&
                context.WindowId == "" && context.WebViewId == "" && context.DocumentEpoch == "" &&
                !context.DocumentLifetime.CanBeCanceled && !session!.IsDocumentCurrent(context), "Unexpected document identity.");
            ExpandedTests.Check(context.BackendScope!.Allow.Single().GetInt32() == 1 &&
                context.BackendScope.Deny.Single().GetString() == "private", "Scope selection drifted.");
            Expect<InvalidOperationException>(() => session!.CreateInvokeAuthorization("excluded"));
            return ValueTask.FromResult(args);
        });
        session = f.Session;
        string[] selection = ["relay"];
        var grant = session.CreateInvokeAuthorization(selection);
        selection[0] = "excluded";
        Expect<UnauthorizedAccessException>(() => Invoke(session, session.CreateInvokeAuthorization()));
        ExpandedTests.Check(Invoke(session, grant).GetString() == "approved", "Policy output was ignored.");
        deny = true;
        Expect<UnauthorizedAccessException>(() => Invoke(session, grant));
        ExpandedTests.Check(policyCalls == 2 && f.Calls == 1, "Wrong grant/policy/dispatch order.");
    }

    private static void Lifetime()
    {
        using var f = new Fixture(p => p.AllowBackend("relay", "echo"), async (args, _, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return args;
        });
        var grant = f.Session.CreateInvokeAuthorization("relay");
        using var caller = new CancellationTokenSource();
        var pending = f.Session.InvokeAsync(grant, "echo", Json("value"), caller.Token).AsTask();
        f.Activate(Fixture.Local);
        ExpandedTests.Check(!pending.IsCompleted && f.Calls == 1, "Navigation affected the backend call.");
        caller.Cancel();
        Expect<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult());
        var shutdown = f.Session.InvokeAsync(grant, "echo", Json("value")).AsTask();
        f.Session.BeginStopping();
        Expect<OperationCanceledException>(() => shutdown.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult());
        Expect<OperationCanceledException>(() => Invoke(f.Session, grant));
        ExpandedTests.Check(f.Calls == 2, "Dispatch continued after shutdown.");
    }

    private static void Limits()
    {
        var registry = new EndpointRegistry();
        var permissions = new EndpointPermissions();
        var calls = 0;
        foreach (var id in new[] { "limited", "normal" })
        {
            registry.Add(id, TestJsonContext.Default.String, TestJsonContext.Default.String, (text, _, _) =>
            {
                calls++;
                return ValueTask.FromResult(text);
            });
            permissions.AllowBackend("relay", id);
        }
        Expect<ArgumentException>(() => registry.SetJsonLimits("unknown"));
        Expect<ArgumentOutOfRangeException>(() => registry.SetJsonLimits("limited", requestBytes: 0));
        Expect<ArgumentOutOfRangeException>(() => registry.SetJsonLimits("limited", responseBytes: int.MaxValue));
        registry.SetJsonLimits("limited", requestBytes: 5, responseBytes: 4);
        permissions.RequireRequestPolicy((request, _) => ValueTask.FromResult<JsonElement?>(
            request.Arguments.GetString() == "x" ? Json("expanded") : request.Arguments));
        using var dispatcher = new EndpointDispatcher(registry, permissions);
        Expect<InvalidOperationException>(() => registry.SetJsonLimits("limited"));
        Expect<InvalidOperationException>(() => permissions.AllowBackend("other", "normal"));
        var grant = dispatcher.CreateInvokeAuthorization("relay");
        string? Send(string value, string id = "limited") =>
            dispatcher.InvokeAsync(grant, id, Json(value)).GetAwaiter().GetResult().GetString();
        ExpandedTests.Check(Send("ab") == "ab", "JSON quotes count against the exact limit.");
        Expect<UnauthorizedAccessException>(() => Send("x"));
        try { Send("abcd"); throw new Exception("Request limit ignored."); }
        catch (PayloadTooLargeException error) when (error.Kind == EndpointPayloadKind.Request && error.LimitBytes == 5) { }
        ExpandedTests.Check(calls == 1, "An oversized request or policy expansion ran the handler.");
        try { Send("abc"); throw new Exception("Response limit ignored."); }
        catch (PayloadTooLargeException error) when (error.Kind == EndpointPayloadKind.Response && error.LimitBytes == 4) { }
        ExpandedTests.Check(Send("abcd", "normal") == "abcd" && calls == 3, "Endpoint limits leaked.");
    }

    private static void StandaloneLifetime()
    {
        var registry = new EndpointRegistry();
        var permissions = new EndpointPermissions();
        var resource = new Resource();
        registry.Add("wait", TestJsonContext.Default.String, TestJsonContext.Default.String, async (value, context, token) =>
        {
            context.BackendResources!.Add(resource);
            await Task.Delay(Timeout.Infinite, token);
            return value;
        });
        permissions.AllowBackend("relay", "wait");
        using var dispatcher = new EndpointDispatcher(registry, permissions);
        var grant = dispatcher.CreateInvokeAuthorization("relay");
        var pending = dispatcher.InvokeAsync(grant, "wait", Json("input")).AsTask();
        dispatcher.Dispose();
        Expect<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult());
        Expect<OperationCanceledException>(() => dispatcher.CreateInvokeAuthorization("relay"));
        ExpandedTests.Check(resource.Disposals == 1, "Standalone shutdown lost a pending resource.");
    }

    private sealed class Resource(bool fail = false) : IDisposable
    {
        internal int Disposals;
        public void Dispose()
        {
            Disposals++;
            if (fail) throw new IOException();
        }
    }

    private static void Resources()
    {
        var retained = new Resource();
        var closed = new Resource();
        var rejected = new Resource();
        var failed = new Resource(true);
        var peer = new Resource();
        var failure = new FormatException();
        BackendResources? previous = null;
        var id = Guid.Empty;
        using var f = new Fixture(p => p.AllowBackend("relay", "echo"), (operation, context, _) =>
        {
            var resources = context.BackendResources!;
            previous = resources;
            switch (operation)
            {
                case "add":
                    id = resources.Add(closed);
                    resources.Add(retained);
                    break;
                case "close": resources.Close(id); break;
                case "fail":
                    resources.Add(failed);
                    resources.Add(peer);
                    throw failure;
            }
            return ValueTask.FromResult(operation);
        });
        var owner = f.Session.CreateInvokeAuthorization("relay");
        var other = f.Session.CreateInvokeAuthorization("relay");
        void Send(InvokeAuthorization grant, string operation)
            => f.Session.InvokeAsync(grant, "echo", Json(operation)).AsTask().GetAwaiter().GetResult();
        Send(owner, "add");
        Expect<InvalidOperationException>(() => previous!.Add(rejected));
        Expect<InvalidOperationException>(() => previous!.Close(id));
        Expect<UnauthorizedAccessException>(() => Send(other, "close"));
        ExpandedTests.Check(closed.Disposals == 0 && rejected.Disposals == 1, "Invalid resource ownership.");
        Send(owner, "close");
        try { Send(owner, "fail"); throw new Exception("Expected cleanup failure."); }
        catch (AggregateException error)
        {
            ExpandedTests.Check(error.InnerExceptions is [FormatException primary, IOException] && primary == failure,
                "Cleanup hid the original handler exception.");
        }
        ExpandedTests.Check(failed.Disposals == 1 && peer.Disposals == 1 && retained.Disposals == 0, "Rollback leaked resources.");
        f.Session.End();
        ExpandedTests.Check(retained.Disposals == 1 && closed.Disposals == 1, "Shutdown missed or repeated cleanup.");
    }

    private static void Isolation()
    {
        var registry = new EndpointRegistry();
        var documents = registry.ForDocumentsOnly();
        documents.Add("echo", TestJsonContext.Default.String, TestJsonContext.Default.String,
            (value, _, _) => ValueTask.FromResult(value));
        registry.Freeze();
        Expect<InvalidOperationException>(() => documents.Add("late", TestJsonContext.Default.String,
            TestJsonContext.Default.String, (value, _, _) => ValueTask.FromResult(value)));
        var permissions = new EndpointPermissions();
        permissions.AllowBackend("relay", "echo");
        var session = new DesktopSession(new DeferredBackend(), registry, permissions);
        session.Start(new QueuedUiDispatcher(() => { }), Fixture.Local);
        try { Expect<UnauthorizedAccessException>(() => Invoke(session, session.CreateInvokeAuthorization("relay"))); }
        finally { session.End(); }

        var failure = new FormatException();
        using var f = new Fixture(p => p.AllowBackend("relay", "echo"), (_, _, _) => throw failure);
        try { Invoke(f.Session, f.Session.CreateInvokeAuthorization("relay")); }
        catch (FormatException error) when (ReferenceEquals(error, failure)) { return; }
        throw new Exception("Lost handler exception.");
    }

    private static JsonElement Invoke(DesktopSession session, InvokeAuthorization grant)
        => session.InvokeAsync(grant, "echo", Json("value")).AsTask().GetAwaiter().GetResult();
}
