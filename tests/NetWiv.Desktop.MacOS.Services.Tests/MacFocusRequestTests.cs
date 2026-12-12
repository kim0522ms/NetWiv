using NetWiv.Desktop;
using NetWiv.Desktop.MacOS;

internal static class MacFocusRequestTests
{
    internal static void Run()
    {
        foreach (var invalidationPoint in new[] { 0, 1, 2 })
        {
            var calls = new List<string>();
            var revoked = invalidationPoint == 0;
            void Validate() { if (revoked) throw new OperationCanceledException("Synthetic owner/document invalidation."); }
            try
            {
                MacFocusRequest.Execute(true, false, Validate,
                    () => { calls.Add("activate"); revoked = invalidationPoint == 1; return 1; },
                    () => { calls.Add("key"); revoked = invalidationPoint == 2; return 1; },
                    () => { calls.Add("browser"); return 1; });
                throw new InvalidOperationException("Revoked focus work was accepted.");
            }
            catch (OperationCanceledException) { }
            string[] expected = invalidationPoint switch { 0 => [], 1 => ["activate"], _ => ["activate", "key"] };
            if (!calls.SequenceEqual(expected)) throw new InvalidOperationException("Focus acquisition continued after native reentrancy revoked its owner or document.");
        }
        var skipped = new List<string>();
        MacFocusRequest.Execute(true, true, () => { }, () => { skipped.Add("activate"); return 0; },
            () => { skipped.Add("key"); return 1; }, () => { skipped.Add("browser"); return 1; });
        if (!skipped.SequenceEqual(["activate"])) throw new InvalidOperationException("An ineligible initial focus request continued.");
        CheckActivationRefusal();
        CheckTransition();
        Console.WriteLine("PASS: focus ownership invalidation stops later native steps and initial rejection is not deferred");
    }

    private static void CheckActivationRefusal()
    {
        var transition = new MacFocusTransition();
        var activations = 0; var keys = 0; var browsers = 0;
        var rejected = transition.Begin(() => { }, 100, () =>
            MacFocusRequest.Execute(true, false, () => { }, () => { activations++; return 0; },
                () => ++keys, () => ++browsers));
        Require(rejected.IsFaulted && transition.Current is null && activations == 1 && keys == 0 && browsers == 0);
        try { rejected.GetAwaiter().GetResult(); throw new Exception("OS activation refusal was accepted."); }
        catch (InvalidOperationException) { }
        var accepted = transition.Begin(() => { }, 100, () =>
            MacFocusRequest.Execute(true, false, () => { }, () => { activations++; return 1; },
                () => ++keys, () => 1));
        Require(!accepted.IsCompleted && keys == 1 && browsers == 0);
        transition.Observe(true, true, 1, () => ++browsers);
        accepted.GetAwaiter().GetResult();
        Require(transition.Current is null && activations == 2 && keys == 1 && browsers == 1);
        Console.WriteLine("PASS: OS activation refusal faults promptly without key/browser entry and a subsequent request remains usable");
    }

    private static void CheckTransition()
    {
        var transition = new MacFocusTransition();
        var requests = 0;
        var entries = 0;
        var revoked = false;
        void Validate() { if (revoked) throw new OperationCanceledException(); }
        var first = transition.Begin(Validate, 100, () => requests++);
        var joined = transition.Begin(Validate, 100, () => requests++);
        Require(ReferenceEquals(first, joined) && requests == 1);
        transition.Observe(true, false, 1, () => ++entries);
        Require(!first.IsCompleted && entries == 0);
        transition.Observe(true, true, 2, () => ++entries);
        first.GetAwaiter().GetResult();
        Require(entries == 1 && transition.Current is null);
        transition.Observe(true, true, 3, () => ++entries);
        Require(entries == 1);
        foreach (var failure in new[] { "revoked", "disabled", "deadline", "browser", "closed", "reentrant" })
        {
            var previousEntries = entries;
            revoked = false;
            var pending = transition.Begin(Validate, 100, () => { });
            if (failure == "revoked") revoked = true;
            if (failure == "closed") transition.Fail(new ObjectDisposedException("Synthetic owner"));
            transition.Observe(failure != "disabled", true, failure == "deadline" ? 100 : 1, () =>
            {
                entries++;
                if (failure == "reentrant") { revoked = true; transition.Fail(new ObjectDisposedException("Synthetic reentrant close")); }
                return failure == "browser" ? 0 : 1;
            });
            Require(pending.IsFaulted && transition.Current is null);
            Require(entries - previousEntries == (failure is "browser" or "reentrant" ? 1 : 0));
            _ = pending.Exception;
        }
        revoked = false;
        var cancelled = transition.Begin(Validate, 100, () => { });
        Task.Run(() => transition.FailWaiter(cancelled, new OperationCanceledException())).GetAwaiter().GetResult();
        Require(cancelled.IsFaulted);
        _ = cancelled.Exception;
        var beforeLateEvent = entries;
        transition.Observe(true, true, 1, () => ++entries);
        Require(entries == beforeLateEvent && transition.Current is null);
        var replacement = transition.Begin(Validate, 100, () => { });
        transition.FailIfCurrent(cancelled, new OperationCanceledException());
        Require(!replacement.IsCompleted && ReferenceEquals(transition.Current, replacement));
        transition.Observe(true, true, 1, () => 1);
        replacement.GetAwaiter().GetResult();
        using var lifetime = new CancellationTokenSource();
        var shared = transition.Begin(() => { }, 100, () => { });
        Task waiting;
        using (UiExecutionContext.Constrain(() => true, lifetime.Token))
        {
            var coalesced = transition.Begin(UiExecutionContext.Capture().Validate, 100, () => throw new InvalidOperationException("Coalesced request restarted activation."));
            Require(ReferenceEquals(shared, coalesced));
            waiting = MacFocusTransition.WaitForCallerAsync(coalesced, UiExecutionContext.Capture());
        }
        lifetime.Cancel();
        try { waiting.WaitAsync(TimeSpan.FromSeconds(1)).GetAwaiter().GetResult(); throw new InvalidOperationException("Revoked joining caller remained pending."); }
        catch (OperationCanceledException) { }
        Require(!shared.IsCompleted && ReferenceEquals(transition.Current, shared));
        transition.Observe(true, true, 1, () => 1);
        shared.GetAwaiter().GetResult();
        Console.WriteLine("PASS: a revoked coalesced caller cancels promptly without cancelling the original native acquisition");
        Console.WriteLine("PASS: event-acknowledged focus coalesces requests and terminates on revocation, policy change, deadline, failure and reentrant close");
    }
    private static void Require(bool condition) { if (!condition) throw new InvalidOperationException("Focus transition assertion failed."); }
}
