using NetWiv.Desktop;

internal static class OwnershipTests
{
    internal static readonly (string Name, Action Run)[] Cases =
    [
        ("ownership controls work before native attachment and initial document readiness", InitialControls),
        ("ownership captures reject reparent transitions and ABA while ignoring page navigation", OwnershipGenerations),
        ("initial native commits during reparent defer authority until the new owner is published", DeferredCommits),
        ("a slow document keeps its reparented view and closing ends the refresh", SlowRefresh)
    ];

    private static void InitialControls()
    {
        using var fixture = new FeatureFixture();
        var source = fixture.Create("source");
        var destination = fixture.Create("destination");
        var sourceHost = fixture.Backend.Windows.First();
        var attachment = sourceHost.DeferChild = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var creation = source.CreateWebViewAsync("initial", new(), new(0, 0, 100, 100)).AsTask();
        fixture.Pump.Until(() => sourceHost.Children.Count == 1);
        var child = fixture.Session.GetWebView("initial");
        var host = sourceHost.Children.Single();
        var ownership = child.CaptureOwnership();
        ExpandedTests.Check(ownership.IsCurrent && child.DocumentLifetime.IsCancellationRequested && !creation.IsCompleted,
            "Object ownership must be capturable before attachment and before the first page exists.");
        var initialBounds = new LogicalRect(1, 2, 120, 130);
        var bounds = WithOwnershipAsync(ownership, () => child.SetBoundsAsync(initialBounds));
        attachment.SetResult(host);
        fixture.Pump.Until(Task.WhenAll(creation, bounds));
        creation.GetAwaiter().GetResult(); bounds.GetAwaiter().GetResult();
        ExpandedTests.Check(host.Bounds == initialBounds && ownership.IsCurrent && child.DocumentLifetime.IsCancellationRequested,
            "Initial layout must not require a privileged page session.");
        var move = WithOwnershipAsync(ownership, () => child.ReparentAsync(destination, new(3, 4, 150, 160)));
        fixture.Pump.Until(move);
        move.GetAwaiter().GetResult();
        ExpandedTests.Check(!ownership.IsCurrent && ReferenceEquals(child.Parent, destination) && host.Refreshes == 0
            && child.DocumentLifetime.IsCancellationRequested, "A pure initial move must not wait for a nonexistent first-document handshake.");
        var current = child.CaptureOwnership();
        var close = WithOwnershipAsync(current, () => child.CloseAsync(current.Lifetime));
        fixture.Pump.Until(close);
        close.GetAwaiter().GetResult();
        ExpandedTests.Check(!current.IsCurrent && host.CloseCount == 1 && fixture.Session.Failure is null,
            "Initial close must commit once without a ready document or a usable document cancellation token.");
    }

    private static void SlowRefresh()
    {
        foreach (var closeWindow in new[] { false, true })
        {
            using var fixture = new FeatureFixture();
            var source = fixture.Create("source");
            var destination = fixture.Create("destination");
            var creation = source.CreateWebViewAsync("slow", new(), new(0, 0, 100, 100)).AsTask();
            fixture.Pump.Until(creation);
            var child = creation.GetAwaiter().GetResult();
            var host = fixture.Backend.Windows.First().Children.Single();
            host.Activate();
            var answered = host.NextRefresh = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var move = child.ReparentAsync(destination, new(1, 1, 100, 100)).AsTask();
            fixture.Pump.Until(() => host.Refreshes == 1);
            ExpandedTests.Check(!move.IsCompleted && !child.IsClosed && ReferenceEquals(child.Parent, destination),
                "A move must stay pending while its document is busy.");
            answered.SetResult();
            fixture.Pump.Until(move);
            move.GetAwaiter().GetResult();
            ExpandedTests.Check(!child.IsClosed && host.CloseCount == 0 && child.CaptureOwnership().IsCurrent && !child.DocumentLifetime.IsCancellationRequested,
                "A late document must complete the move and keep its view.");

            host.NextRefresh = new(TaskCreationOptions.RunContinuationsAsynchronously); // Never answers.
            var stuck = child.ReparentAsync(source, new(2, 2, 100, 100)).AsTask();
            fixture.Pump.Until(() => host.Refreshes == 2);
            var close = (closeWindow ? source.CloseAsync() : child.CloseAsync()).AsTask();
            fixture.Pump.Until(Task.WhenAll(close, stuck.ContinueWith(_ => { }, TaskScheduler.Default)));
            close.GetAwaiter().GetResult();
            ExpandedTests.Check(stuck.Exception?.InnerException is ObjectDisposedException && child.IsClosed && host.CloseCount == 1
                && fixture.Session.Failure is null, "Closing must end a refresh whose document never answers and close the view once.");
        }
    }

    private static void OwnershipGenerations()
    {
        using var fixture = new FeatureFixture();
        var source = fixture.Create("source");
        var destination = fixture.Create("destination");
        var creation = source.CreateWebViewAsync("aba", new(), new(0, 0, 100, 100)).AsTask();
        fixture.Pump.Until(creation);
        var child = creation.GetAwaiter().GetResult();
        var host = fixture.Backend.Windows.First().Children.Single();
        host.Activate();
        var original = child.CaptureOwnership();
        var gate = host.NextReparent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = child.ReparentAsync(destination, new(5, 6, 170, 180)).AsTask();
        fixture.Pump.Until(() => host.Reparents == 1);
        ExpandedTests.Check(!original.IsCurrent && !original.Lifetime.IsCancellationRequested,
            "Ownership must revoke at move admission rather than waiting for parent publication or object closure.");
        ExpandedTests.Expect<OperationCanceledException>(() => child.CaptureOwnership());
        gate.SetResult();
        fixture.Pump.Until(first); first.GetAwaiter().GetResult();
        var second = child.ReparentAsync(source, new(7, 8, 190, 200)).AsTask();
        fixture.Pump.Until(second); second.GetAwaiter().GetResult();
        ExpandedTests.Check(ReferenceEquals(child.Parent, original.Parent) && !original.IsCurrent,
            "Returning to the same parent cannot revive an earlier ownership generation.");
        var current = child.CaptureOwnership();
        host.Invalidate();
        ExpandedTests.Check(current.IsCurrent && !current.Lifetime.IsCancellationRequested,
            "An unrelated page navigation must not revoke trusted selected-view ownership.");
    }

    private static void DeferredCommits()
    {
        foreach (var navigateAgain in new[] { false, true })
        {
            using var fixture = new FeatureFixture();
            var source = fixture.Create("source");
            var destination = fixture.Create("destination");
            var creation = source.CreateWebViewAsync("inflight", new(), new(0, 0, 100, 100)).AsTask();
            fixture.Pump.Until(creation);
            var child = creation.GetAwaiter().GetResult();
            var host = fixture.Backend.Windows.First().Children.Single();
            var calls = 0;
            string? invocationOwner = null;
            fixture.Session.Endpoints.Add("ownership.echo", TestJsonContext.Default.String, TestJsonContext.Default.String,
                (string value, EndpointContext context, CancellationToken _) =>
                {
                    calls++; invocationOwner = context.WindowId;
                    return ValueTask.FromResult(value);
                });
            fixture.Session.Permissions.AllowLocal("ownership.echo");
            DocumentActivation? inflight = null;
            host.DuringNativeReparent = () =>
            {
                inflight = host.Activate(); // Native parent has moved; managed Parent is still source.
                ExpandedTests.Check(inflight.IsDeferred && inflight.BootstrapScript.Length == 0 && host.Activation is null
                    && child.DocumentLifetime.IsCancellationRequested, "An initial commit in the ownership transition cannot mint source-parent authority.");
                Send(child, inflight);
                if (navigateAgain) host.Invalidate();
            };
            var move = child.ReparentAsync(destination, new(10, 20, 210, 220)).AsTask();
            fixture.Pump.Until(move); move.GetAwaiter().GetResult();
            ExpandedTests.Check(inflight is { IsDeferred: true } && calls == 0 && ReferenceEquals(child.Parent, destination),
                "No endpoint work may enter under an old-owner activation while the native view moves.");
            if (navigateAgain)
            {
                ExpandedTests.Check(host.Refreshes == 0 && host.Activation is null,
                    "Navigation must discard the deferred obsolete commit instead of awaiting a replacement page that is not ready.");
                host.Activate(); // The replacement page commits after stable destination ownership.
            }
            else ExpandedTests.Check(host.Refreshes == 1, "A deferred ready document needs a fresh actual-native handshake after parent publication.");
            ExpandedTests.Check(host.Activation is { IsDeferred: false } && child.IsDocumentCurrent(host.Activation.Epoch),
                "The surviving or replacement document must receive a live bridge once ownership is stable.");
            Send(child, host.Activation!);
            fixture.Pump.Until(() => calls == 1);
            ExpandedTests.Check(invocationOwner == destination.Id && fixture.Session.Failure is null,
                "The first admitted page invocation must identify the newly committed managed parent.");
        }
    }

    private static async Task WithOwnershipAsync(WebViewOwnershipAdmission ownership, Func<ValueTask> operation)
    {
        using var scope = UiExecutionContext.Constrain(() => ownership.IsCurrent, ownership.Lifetime);
        await operation();
    }
    private static void Send(DesktopWebView child, DocumentActivation activation) => child.Callbacks.MessageReceived(new(
        "{\"version\":1,\"type\":\"invoke\",\"id\":\"ownership\",\"endpoint\":\"ownership.echo\",\"args\":\"value\",\"epoch\":\""
        + activation.Epoch + "\",\"capability\":\"" + activation.Capability + "\"}", Fixture.Local, NativeFrameKind.MainFrame));
}
