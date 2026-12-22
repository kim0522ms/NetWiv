using System.Runtime.CompilerServices;

/// <summary>A check waits for an event, not for a duration. The limit only ends a hang, so it is far
/// above any delay of a busy machine, and the failure names the event that did not happen.</summary>
internal static class Observation
{
    internal static readonly TimeSpan Limit = TimeSpan.FromMinutes(1);

    internal static async Task Observed(this Task task, [CallerArgumentExpression(nameof(task))] string? awaited = null,
        [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        try { await task.WaitAsync(Limit).ConfigureAwait(false); }
        catch (TimeoutException) when (!task.IsCompleted) { throw Missing(awaited, file, line); }
    }

    internal static async Task<T> Observed<T>(this Task<T> task, [CallerArgumentExpression(nameof(task))] string? awaited = null,
        [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        try { return await task.WaitAsync(Limit).ConfigureAwait(false); }
        catch (TimeoutException) when (!task.IsCompleted) { throw Missing(awaited, file, line); }
    }

    private static TimeoutException Missing(string? awaited, string file, int line)
        => new($"Not observed within {Limit.TotalSeconds:F0} seconds: {awaited} ({file[(file.LastIndexOfAny(['/', '\\']) + 1)..]}:{line}).");
}
