using NetWiv.Desktop;

internal static class ExecutionContextTests
{
    internal static readonly (string Name, Action Run)[] Cases =
    [
        ("ordinary suppression and nested unchanged cleanup scopes allocate no context maps", UnchangedScopes),
        ("cleanup marker restores nested scopes and captured execution context after exceptions", CapturedScopes),
        ("document constraints and cleanup suppression flow across await without widening authority", AwaitedScopes),
        ("queued cleanup retains its marker while revoked document and cancelled admission stay denied", QueuedScopes),
        ("captured nested cancellation notifies once without borrowing the canceler's cleanup authority", CancellationFlow),
        ("captured cancellation handles already-cancelled tokens disposal and predicate-only guards", CancellationLifetime),
        ("a synchronous cancellation callback failure rolls back registration and restores caller scope", CancellationFailure)
    ];

    private static void UnchangedScopes()
    {
        using (UiExecutionContext.Suppress())
        {
            Check(AllocatesNothing(SuppressMany), "An unchanged ordinary scope allocated per-call state.");
        }
        using (UiExecutionContext.System())
        {
            Check(AllocatesNothing(SystemMany), "An unchanged cleanup scope allocated per-call state.");
        }
        Check(!UiExecutionContext.IsSystem && UiExecutionContext.Current is null, "The allocation check leaked cleanup authority.");

        // A collection on another thread can charge the unused rest of this thread's allocation
        // buffer to one sample. Per-call state would show in every sample.
        static bool AllocatesNothing(Action scopes)
        {
            scopes();
            for (var sample = 0; sample < 100; sample++)
            {
                var before = GC.GetAllocatedBytesForCurrentThread();
                scopes();
                if (GC.GetAllocatedBytesForCurrentThread() == before) return true;
            }
            return false;
        }
        static void SuppressMany() { for (var index = 0; index < 4096; index++) { using var scope = UiExecutionContext.Suppress(); } }
        static void SystemMany() { for (var index = 0; index < 4096; index++) { using var scope = UiExecutionContext.System(); } }
    }

    private static void CapturedScopes()
    {
        ExecutionContext? captured;
        using (UiExecutionContext.System())
        {
            Check(UiExecutionContext.IsSystem, "The cleanup scope was not entered.");
            using (UiExecutionContext.Suppress())
            {
                Check(!UiExecutionContext.IsSystem, "Suppression retained cleanup admission.");
                using (UiExecutionContext.System()) Check(UiExecutionContext.IsSystem, "Nested cleanup admission was lost.");
                Check(!UiExecutionContext.IsSystem, "Nested cleanup disposal did not restore ordinary admission.");
            }
            Check(UiExecutionContext.IsSystem, "Suppression disposal did not restore cleanup admission.");
            captured = ExecutionContext.Capture();
        }
        Check(!UiExecutionContext.IsSystem, "Cleanup disposal contaminated the caller.");
        Expect<ScopeFailure>(() => ExecutionContext.Run(captured!, _ =>
        {
            Check(UiExecutionContext.IsSystem && UiExecutionContext.Current is null, "The captured cleanup context did not restore.");
            using var suppressed = UiExecutionContext.Suppress();
            Check(!UiExecutionContext.IsSystem, "The captured context could not suppress cleanup authority.");
            throw new ScopeFailure();
        }, null));
        Check(!UiExecutionContext.IsSystem && UiExecutionContext.Current is null, "A captured-context exception leaked authority.");
    }

    private static void AwaitedScopes() => CheckAsync().GetAwaiter().GetResult();
    private static async Task CheckAsync()
    {
        using var caller = new CancellationTokenSource();
        using var target = new CancellationTokenSource();
        using var document = UiExecutionContext.Enter(new UiExecutionLease(() => true, caller.Token));
        using var constrained = UiExecutionContext.Constrain(() => true, target.Token);
        var lease = UiExecutionContext.Current;
        var guard = UiExecutionContext.Capture();
        await Task.Yield();
        await Task.Run(async () =>
        {
            Check(ReferenceEquals(UiExecutionContext.Current, lease) && !UiExecutionContext.IsSystem, "The constraint did not flow into the worker.");
            using (UiExecutionContext.System())
            {
                await Task.Yield();
                Check(UiExecutionContext.IsSystem && UiExecutionContext.Current is null, "Cleanup state did not flow across await.");
                await Task.Run(() =>
                {
                    using var nativeEntry = UiExecutionContext.Suppress();
                    Check(!UiExecutionContext.IsSystem && UiExecutionContext.Current is null, "A native-entry suppression retained authority.");
                });
                Check(UiExecutionContext.IsSystem, "A worker suppression changed its parent's cleanup state.");
            }
            Check(ReferenceEquals(UiExecutionContext.Current, lease) && !UiExecutionContext.IsSystem, "Cleanup disposal did not restore the document constraint.");
            caller.Cancel();
            Expect<OperationCanceledException>(guard.Validate);
        });
        Check(ReferenceEquals(UiExecutionContext.Current, lease) && !UiExecutionContext.IsSystem, "A child execution context changed its parent.");
        Expect<OperationCanceledException>(guard.Validate);
    }

    private static void QueuedScopes()
    {
        var dispatcher = new QueuedUiDispatcher(() => { });
        using var document = new CancellationTokenSource();
        Task<int> stale, cleanup;
        var changes = 0;
        using (UiExecutionContext.System())
        {
            cleanup = dispatcher.InvokeAsync(() =>
            {
                Check(UiExecutionContext.IsSystem && UiExecutionContext.Current is null, "Queued cleanup lost its captured marker.");
                return 7;
            }).AsTask();
            using var suppressed = UiExecutionContext.Suppress();
            using var constraint = UiExecutionContext.Constrain(() => true, document.Token);
            Check(!UiExecutionContext.IsSystem, "A document constraint inherited cleanup admission.");
            stale = dispatcher.InvokeAsync(() => ++changes).AsTask();
        }
        document.Cancel();
        dispatcher.Drain();
        Expect<OperationCanceledException>(() => stale.GetAwaiter().GetResult());
        Check(cleanup.Result == 7 && changes == 0, "Revocation changed cleanup ownership or admitted stale work.");
        dispatcher.CloseAdmission();
        using (UiExecutionContext.System())
        {
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            Expect<OperationCanceledException>(() => dispatcher.InvokeAsync(() => ++changes, cancelled.Token));
            using (UiExecutionContext.Suppress()) Expect<InvalidOperationException>(() => dispatcher.Post(() => ++changes));
            using (UiExecutionContext.Constrain(() => true, CancellationToken.None))
                Expect<InvalidOperationException>(() => dispatcher.Post(() => ++changes));
            cleanup = dispatcher.InvokeAsync(() => UiExecutionContext.IsSystem ? 9 : -1).AsTask();
        }
        dispatcher.Drain();
        Check(cleanup.Result == 9 && changes == 0 && !UiExecutionContext.IsSystem, "Shutdown cleanup or caller context restoration failed.");
        dispatcher.Stop();
    }

    private static void CancellationFlow()
    {
        using var parent = new CancellationTokenSource();
        using var child = new CancellationTokenSource();
        var notifications = 0;
        IDisposable registration;
        using (UiExecutionContext.Enter(new UiExecutionLease(() => true, parent.Token)))
        using (UiExecutionContext.Constrain(() => true, child.Token))
        using (UiExecutionContext.Constrain(() => true, child.Token))
        {
            registration = UiExecutionContext.Capture().RegisterCancellation(() =>
            {
                Check(UiExecutionContext.Current is not null && !UiExecutionContext.IsSystem,
                    "The callback borrowed the canceler's host or cleanup context.");
                Expect<InvalidOperationException>(UiExecutionContext.RequireHostContext);
                Interlocked.Increment(ref notifications);
            });
        }
        using (registration)
        using (UiExecutionContext.System())
        {
            Task.WhenAll(Task.Run(parent.CancelAsync), Task.Run(child.CancelAsync)).GetAwaiter().GetResult();
            Check(notifications == 1 && UiExecutionContext.IsSystem && UiExecutionContext.Current is null,
                "Nested cancellation duplicated notification or changed the canceler's context.");
        }
        Check(!UiExecutionContext.IsSystem, "Cancellation notification leaked cleanup authority.");
    }

    private static void CancellationLifetime()
    {
        using var parent = new CancellationTokenSource();
        using var child = new CancellationTokenSource();
        var notifications = 0;
        UiExecutionGuard guard;
        using (UiExecutionContext.Enter(new UiExecutionLease(() => true, parent.Token)))
        using (UiExecutionContext.Constrain(() => true, child.Token)) guard = UiExecutionContext.Capture();
        var registration = guard.RegisterCancellation(() => notifications++);
        registration.Dispose(); registration.Dispose();
        parent.Cancel(); child.Cancel();
        Check(notifications == 0, "A disposed registration still notified.");
        using (guard.RegisterCancellation(() => notifications++))
            Check(notifications == 1, "An already-cancelled lifetime did not notify synchronously exactly once.");
        var current = true;
        using (UiExecutionContext.Constrain(() => current, CancellationToken.None))
        {
            var predicate = UiExecutionContext.Capture();
            using var observer = predicate.RegisterCancellation(() => notifications++);
            current = false;
            Check(notifications == 1, "A predicate-only guard invented a lifetime cancellation.");
            Expect<OperationCanceledException>(predicate.Validate);
        }
        using (UiExecutionContext.Capture().RegisterCancellation(() => notifications++))
            Check(notifications == 1, "A host guard invented a cancellation lifetime.");
    }

    private static void CancellationFailure()
    {
        using var parent = new CancellationTokenSource();
        using var child = new CancellationTokenSource();
        parent.Cancel();
        var notifications = 0;
        using (UiExecutionContext.System())
        {
            Expect<ScopeFailure>(() =>
            {
                using var document = UiExecutionContext.Enter(new UiExecutionLease(() => true, parent.Token));
                using var constrained = UiExecutionContext.Constrain(() => true, child.Token);
                UiExecutionContext.Capture().RegisterCancellation(() =>
                {
                    Check(!UiExecutionContext.IsSystem && UiExecutionContext.Current is not null, "Synchronous cancellation lost the registering context.");
                    notifications++;
                    throw new ScopeFailure();
                });
            });
            Check(UiExecutionContext.IsSystem && UiExecutionContext.Current is null, "A failed registration did not restore the caller scope.");
            child.Cancel();
        }
        Check(notifications == 1 && !UiExecutionContext.IsSystem, "Failed registration retained a live callback or leaked cleanup authority.");
    }

    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    private static void Expect<T>(Action action) where T : Exception
    {
        try { action(); } catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }
    private sealed class ScopeFailure : Exception;
}
