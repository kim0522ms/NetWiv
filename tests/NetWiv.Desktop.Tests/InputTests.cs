using NetWiv.Desktop;

internal static class InputTests
{
    internal static readonly (string Name, Action Run)[] Cases =
    [
        ("WebView focus and external drop controls honor separate native capabilities and document leases", Operations),
        ("WebView input events defer callbacks copy paths and reject revoked window generations", Events),
        ("WebView reparent suppresses intermediate owner input until ownership commits", ReparentEvents)
    ];

    private static void Operations()
    {
        using var fixture = new FeatureFixture();
        var window = fixture.Create("main");
        var host = fixture.Backend.Windows.Single();
        var caps = window.WebView.GetInputCapabilitiesAsync().AsTask();
        fixture.Until(() => caps.IsCompleted);
        ExpandedTests.Check(caps.Result.HasFlag(WebViewInputCapabilities.FocusTraversal)
            && !caps.Result.HasFlag(WebViewInputCapabilities.NativeFileDrop), "Native file routing is independent of browser focus and drop disabling.");
        foreach (var direction in Enum.GetValues<WebViewFocusDirection>())
        {
            var focus = window.WebView.FocusAsync(direction).AsTask();
            fixture.Until(() => focus.IsCompleted);
            focus.GetAwaiter().GetResult();
        }
        ExpandedTests.Check(host.FocusMoves.SequenceEqual(Enum.GetValues<WebViewFocusDirection>()), "Focus directions must reach the native engine unchanged.");
        var disable = window.WebView.SetExternalDropModeAsync(ExternalDropMode.Disabled).AsTask();
        fixture.Until(() => disable.IsCompleted);
        disable.GetAwaiter().GetResult();
        var nativeFiles = window.WebView.SetExternalDropModeAsync(ExternalDropMode.NativeFiles).AsTask();
        fixture.Until(() => nativeFiles.IsCompleted);
        ExpandedTests.Check(nativeFiles.IsFaulted && nativeFiles.Exception!.InnerException is NotSupportedException
            && host.DropMode == ExternalDropMode.Disabled, "Unsupported file routing cannot mutate browser drop behavior and pass.");
        host.InputCapabilities &= ~WebViewInputCapabilities.FocusTraversal;
        var traversal = window.WebView.FocusAsync(WebViewFocusDirection.Next).AsTask();
        fixture.Until(() => traversal.IsCompleted);
        ExpandedTests.Check(traversal.IsFaulted && host.FocusMoves.Count == 3, "Programmatic focus cannot imply traversal support.");
        var context = fixture.Activate(window);
        var stale = fixture.Session.InvokeForDocumentAsync(context, w => w.WebView.FocusAsync()).AsTask();
        fixture.Ui.Drain();
        host.Callbacks.InvalidateDocument();
        fixture.Until(() => stale.IsCompleted);
        ExpandedTests.Check(stale.IsCanceled && host.FocusMoves.Count == 3 && fixture.Session.Failure is null,
            "Focus must preserve the calling document's lease through the backend queue.");
        ExpandedTests.Expect<ArgumentOutOfRangeException>(() => window.WebView.FocusAsync((WebViewFocusDirection)99));
        ExpandedTests.Expect<ArgumentOutOfRangeException>(() => window.WebView.SetExternalDropModeAsync((ExternalDropMode)99));
    }

    private static void Events()
    {
        using var fixture = new FeatureFixture();
        var window = fixture.Create("main");
        var host = fixture.Backend.Windows.Single();
        fixture.Activate(window);
        var focused = 0;
        var dragged = 0;
        FileDragEvent? received = null;
        void CheckScope() => ExpandedTests.Check(!host.InsideNative && !UiExecutionContext.IsSystem && UiExecutionContext.Current is null,
            "Input subscribers cannot run inside native ingress or inherit framework authority.");
        window.WebView.FocusChanged += change => { CheckScope(); if (change.Focused) focused++; };
        window.WebView.FileDrag += change => { CheckScope(); dragged++; received = change; };
        host.InsideNative = true;
        host.Callbacks.WebViewFocusChanged!(new(true));
        host.Callbacks.FileDrag!(new(FileDragKind.Entered, new(10.5, 20.25), ["old-path"]));
        host.InsideNative = false;
        ExpandedTests.Check(focused == 0 && dragged == 0, "Native input only captures immutable state synchronously.");
        host.Callbacks.InvalidateDocument();
        fixture.DrainPending();
        ExpandedTests.Check(focused == 0 && dragged == 0, "Navigation must revoke already queued input events.");
        fixture.Activate(window);
        var paths = new List<string> { "captured-path" };
        host.Callbacks.WebViewFocusChanged!(new(true));
        host.Callbacks.FileDrag!(new(FileDragKind.Dropped, new(-2.5, 8), paths));
        paths[0] = "changed-path";
        fixture.Until(() => focused == 1 && dragged == 1);
        ExpandedTests.Check(received!.Paths.Single() == "captured-path" && received.Position == new LogicalPoint(-2.5, 8),
            "File paths are copied and coordinates remain local logical values.");
        ExpandedTests.Expect<NotSupportedException>(() => ((IList<string>)received.Paths)[0] = "write");
        host.Callbacks.WebViewFocusChanged!(new(true));
        host.Callbacks.Closed();
        fixture.DrainPending();
        ExpandedTests.Check(focused == 1 && dragged == 1, "Close must revoke pending input and detach subscribers.");
        var replacement = fixture.Create("main");
        host.Callbacks.WebViewFocusChanged!(new(true));
        var replacementFocus = 0;
        replacement.WebView.FocusChanged += _ => replacementFocus++;
        fixture.Backend.Windows.Last().Callbacks.WebViewFocusChanged!(new(true));
        fixture.Until(() => replacementFocus == 1);
        ExpandedTests.Check(focused == 1, "Reused window labels cannot revive a closed WebView's callbacks.");
    }

    private static void ReparentEvents()
    {
        using var fixture = new FeatureFixture();
        var first = fixture.Create("first");
        var second = fixture.Create("second");
        var creation = first.CreateWebViewAsync("child", new(), new(0, 0, 100, 100)).AsTask();
        fixture.Until(() => creation.IsCompleted);
        var child = creation.GetAwaiter().GetResult();
        var host = fixture.Backend.Windows[0].Children.Single();
        host.Activate();
        var events = 0;
        child.FocusChanged += _ =>
        {
            ExpandedTests.Check(ReferenceEquals(child.Parent, second) && !UiExecutionContext.IsSystem,
                "Post-move input must identify the committed current owner.");
            events++;
        };
        var moveGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.NextReparent = moveGate;
        var move = child.ReparentAsync(second, new(10, 20, 200, 150)).AsTask();
        fixture.Until(() => host.Reparents == 1);
        child.Callbacks.WebViewFocusChanged!(new(true));
        fixture.DrainPending();
        ExpandedTests.Check(events == 0, "Native input cannot publish the intermediate reparent owner.");
        moveGate.SetResult();
        fixture.Until(() => move.IsCompleted);
        move.GetAwaiter().GetResult();
        child.Callbacks.WebViewFocusChanged!(new(true));
        fixture.Until(() => events == 1);
        var close = child.CloseAsync().AsTask();
        fixture.Until(() => close.IsCompleted);
        child.Callbacks.WebViewFocusChanged!(new(true));
        fixture.DrainPending();
        ExpandedTests.Check(events == 1, "Closed child views cannot deliver input into surviving windows.");
    }
}
