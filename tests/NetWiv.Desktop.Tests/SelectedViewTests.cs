using System.Diagnostics;
using NetWiv.Desktop;

internal static class SelectedViewTests
{
    internal static readonly (string Name, Action Run)[] Cases =
    [
        ("child close tickets cancel independently before commit and share accepted native teardown", CloseTickets),
        ("child reparent before close admission revokes the selected document ticket", CloseAfterReparent),
        ("operation constraints retain caller and target lifetimes without cleanup admission", ComposedConstraints),
        ("selected view constraints survive awaited backend queues and reject post-reparent mutation", DeferredMutation)
    ];

    private static void CloseTickets()
    {
        foreach (var closeParent in new[] { false, true })
        {
            using var fixture = new FeatureFixture();
            var parent = fixture.Create("owner");
            var child = CreateChild(fixture, parent);
            var host = fixture.Backend.Windows.Single().Children.Single();
            host.Activate();
            using var cancellation = new CancellationTokenSource();
            var previousWakes = fixture.Wakes;
            var guest = child.CloseAsync(cancellation.Token).AsTask();
            WaitForWake(fixture, previousWakes); // The ticket is queued; its close-mark turn has not executed.
            cancellation.Cancel();
            var trusted = closeParent ? parent.CloseAsync().AsTask() : child.CloseAsync().AsTask();
            fixture.Until(() => guest.IsCompleted && trusted.IsCompleted);
            trusted.GetAwaiter().GetResult();
            ExpandedTests.Check(guest.IsCanceled && host.CloseCount == 1 && child.IsClosed && fixture.Session.Failure is null,
                "A rejected guest ticket cannot poison a concurrent trusted child close or parent shutdown.");
        }
        using var accepted = new FeatureFixture();
        var owner = accepted.Create("owner");
        var committed = CreateChild(accepted, owner);
        var native = accepted.Backend.Windows.Single().Children.Single();
        native.Activate();
        var document = committed.DocumentLifetime;
        var gate = native.NextClose = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = committed.CloseAsync(document).AsTask();
        accepted.Until(() => native.CloseCount == 1);
        ExpandedTests.Check(document.IsCancellationRequested && !first.IsCompleted,
            "The close must revoke its document at commit and retain ownership of pending native teardown.");
        var second = committed.CloseAsync().AsTask();
        gate.SetResult();
        accepted.Until(() => first.IsCompleted && second.IsCompleted);
        first.GetAwaiter().GetResult(); second.GetAwaiter().GetResult();
        ExpandedTests.Check(native.CloseCount == 1 && accepted.Session.Failure is null,
            "Cancellation caused by committed closure cannot turn accepted teardown into a canceled operation.");
    }

    private static void CloseAfterReparent()
    {
        foreach (var ownershipOnly in new[] { false, true })
        {
            using var fixture = new FeatureFixture();
            var source = fixture.Create("source");
            var destination = fixture.Create("destination");
            var child = CreateChild(fixture, source);
            var host = fixture.Backend.Windows.First().Children.Single();
            if (!ownershipOnly) host.Activate();
            var selected = child.CaptureOwnership();
            var selectedDocument = child.DocumentLifetime;
            var move = child.ReparentAsync(destination, new(10, 20, 200, 150)).AsTask();
            var close = ownershipOnly ? CloseSelectedAsync(child, selected)
                : child.CloseAsync(selectedDocument).AsTask();
            fixture.Until(() => move.IsCompleted && close.IsCompleted);
            move.GetAwaiter().GetResult();
            ExpandedTests.Check(close.IsCanceled && ReferenceEquals(child.Parent, destination) && !child.IsClosed
                && host.CloseCount == 0 && !selected.Lifetime.IsCancellationRequested && fixture.Session.Failure is null,
                "A close authorized for the former owner must fail final admission, including before the first document is ready.");
        }
    }

    private static async Task CloseSelectedAsync(DesktopWebView child, WebViewOwnershipAdmission selected)
    {
        using var scope = UiExecutionContext.Constrain(() => selected.IsCurrent, selected.Lifetime);
        await child.CloseAsync(selected.Lifetime);
    }

    private static void ComposedConstraints()
    {
        foreach (var revoke in new[] { "caller", "target", "predicate", "navigation" })
        {
            using var fixture = new FeatureFixture();
            var caller = fixture.Create("caller");
            var target = fixture.Create("target");
            var callerContext = fixture.Activate(caller);
            fixture.Activate(target);
            var selected = target.WebView.CaptureOwnership();
            var allowed = true;
            var operation = fixture.Session.InvokeForDocumentAsync(callerContext, async _ =>
            {
                using var scope = UiExecutionContext.Constrain(() => allowed && selected.IsCurrent, selected.Lifetime);
                await target.Host.SetTitleAsync("selected-update");
            }).AsTask();
            fixture.Ui.Drain(); // The constrained wrapper has queued the backend mutation.
            if (revoke == "caller") caller.Callbacks.InvalidateDocument();
            else if (revoke == "target") target.Callbacks.Closed();
            else if (revoke == "navigation") target.Callbacks.InvalidateDocument();
            else allowed = false;
            fixture.Until(() => operation.IsCompleted);
            ExpandedTests.Check((revoke == "navigation"
                    ? operation.IsCompletedSuccessfully && fixture.Backend.Windows.Last().Title == "selected-update"
                    : operation.IsCanceled && fixture.Backend.Windows.Last().Title != "selected-update")
                && fixture.Session.Failure is null, "Caller, object ownership and predicate must remain required without coupling target controls to its page navigation.");
        }
        using var admission = new FeatureFixture();
        Task<int> ordinary;
        using (UiExecutionContext.System())
        using (UiExecutionContext.Constrain(() => true, CancellationToken.None))
            ordinary = admission.Ui.InvokeAsync(() => 1).AsTask();
        admission.Ui.CloseAdmission();
        var cleanup = admission.Ui.InvokeSystemAsync(() => 7).AsTask();
        admission.Until(() => ordinary.IsCompleted && cleanup.IsCompleted);
        ExpandedTests.Check(ordinary.IsFaulted && cleanup.Result == 7,
            "Adding a target constraint must never retain or increase framework cleanup admission.");
    }

    private static void DeferredMutation()
    {
        using var fixture = new FeatureFixture();
        var caller = fixture.Create("caller");
        var source = fixture.Create("source");
        var destination = fixture.Create("destination");
        var context = fixture.Activate(caller);
        var child = CreateChild(fixture, source);
        var host = fixture.Backend.Windows[1].Children.Single();
        host.Activate();
        var selected = child.CaptureOwnership();
        var gate = host.NextBounds = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = fixture.Session.InvokeForDocumentAsync(context, async _ =>
        {
            using var scope = UiExecutionContext.Constrain(() => selected.IsCurrent, selected.Lifetime);
            await child.SetBoundsAsync(new(99, 99, 999, 999));
        }).AsTask();
        fixture.Until(() => host.BoundsRequests == 1);
        var movedBounds = new LogicalRect(5, 6, 200, 150);
        var move = child.ReparentAsync(destination, movedBounds).AsTask();
        fixture.Until(() => move.IsCompleted);
        move.GetAwaiter().GetResult();
        ExpandedTests.Check(fixture.Session.IsDocumentCurrent(context), "The caller remains authorized while the selected view changes owners.");
        gate.SetResult();
        fixture.Until(() => operation.IsCompleted);
        ExpandedTests.Check(operation.IsCanceled && !selected.Lifetime.IsCancellationRequested && host.Bounds == movedBounds && ReferenceEquals(child.Parent, destination)
            && fixture.Session.Failure is null, "A delayed backend queue must retain both caller and selected-view constraints after reparent.");
    }

    private static DesktopWebView CreateChild(FeatureFixture fixture, DesktopWindow parent)
    {
        var creation = parent.CreateWebViewAsync("selected", new(), new(0, 0, 100, 100)).AsTask();
        fixture.Until(() => creation.IsCompleted);
        return creation.GetAwaiter().GetResult();
    }
    private static void WaitForWake(FeatureFixture fixture, int previous)
    {
        var timeout = Stopwatch.StartNew();
        while (fixture.Wakes == previous && timeout.Elapsed < TimeSpan.FromSeconds(5)) Thread.Sleep(1);
        ExpandedTests.Check(fixture.Wakes != previous, "The child close ticket was not queued.");
    }
}
