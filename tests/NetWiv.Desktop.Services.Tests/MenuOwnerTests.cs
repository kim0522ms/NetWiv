using NetWiv.Desktop.Services;

internal static class MenuOwnerTests
{
    internal static void Run()
    {
        var registry = new MenuOwnerRegistry();
        var first = new object(); var second = new object(); var third = new object();
        Check.That(registry.Acquire(first, [0, 1]).SequenceEqual(new nint[] { 0, 1 }), "The application slot and native window must be claimed together.");
        Check.Throws<InvalidOperationException>(() => registry.Acquire(second, [2, 1]));
        Check.That(registry.Acquire(third, [2]).SequenceEqual(new nint[] { 2 }), "A failed duplicate-window preflight must not retain another requested slot.");
        Check.Throws<InvalidOperationException>(() => registry.Acquire(second, [0]));
        Check.That(registry.Acquire(first, [0, 1]).Length == 0, "The current owner must be able to replace its own projections.");
        var provisional = registry.Acquire(first, [0, 1, 3]);
        registry.Release(first, provisional); // Native preparation failed.
        Check.That(registry.Acquire(second, [3]).SequenceEqual(new nint[] { 3 }), "Failed native preparation must release only provisional claims.");
        registry.Release(first, [3]);
        Check.Throws<InvalidOperationException>(() => registry.Acquire(third, [3]));
        Check.Throws<InvalidOperationException>(() => registry.Acquire(second, [0]));
        registry.Release(first, [1]); // Native window closed; application menu survives.
        Check.That(registry.Acquire(second, [1]).SequenceEqual(new nint[] { 1 }), "Native close must free that window slot for a new owner.");
        registry.Release(first, [0]);
        registry.Acquire(second, [0]);
        registry.Release(first, [0]); // Stale disposal from the former owner.
        Check.Throws<InvalidOperationException>(() => registry.Acquire(third, [0]));
        registry.Release(second, [0, 1, 3]); registry.Release(third, [2]);
        Check.That(registry.CurrentOwners.Count == 0, "Disposal must release application and window ownership without retaining old services.");

        registry.Acquire(first, [1]);
        var original = new MacMenuDriver.Attachment(1, 0, new MacMenuDriver.NativeMenu(), MenuPlacement.Window);
        var current = new List<MacMenuDriver.Attachment> { original };
        var capturedClose = current.ToArray();
        var replacement = new MacMenuDriver.Attachment(1, 0, new MacMenuDriver.NativeMenu(), MenuPlacement.Window);
        current[0] = replacement;
        var staleRemoved = MacMenuDriver.RemoveCaptured(current, capturedClose);
        if (staleRemoved.Length != 0) registry.Release(first, [1]);
        Check.That(staleRemoved.Length == 0 && ReferenceEquals(current.Single(), replacement),
            "A queued close must not remove a replacement attachment using the same native slot.");
        Check.Throws<InvalidOperationException>(() => registry.Acquire(second, [1]));
        var actualRemoved = MacMenuDriver.RemoveCaptured(current, current.ToArray());
        if (actualRemoved.Length != 0) registry.Release(first, [1]);
        Check.That(actualRemoved.Length == 1 && ReferenceEquals(actualRemoved[0], replacement) && current.Count == 0,
            "Closing the captured current attachment must remove its exact ownership generation.");
        registry.Acquire(second, [1]); registry.Release(second, [1]);
    }
}
