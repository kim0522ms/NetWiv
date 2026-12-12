namespace NetWiv.Desktop.Extensions;

public enum DesktopLogLevel { Trace, Debug, Information, Warning, Error, Critical }
public sealed record DesktopLogEntry(DateTimeOffset Timestamp, DesktopLogLevel Level, string Category, string Message);

/// <summary>Explicit sink only; no automatic files, environment inventory, exception dump or retention.</summary>
public sealed class DesktopLogger
{
    private readonly Action<DesktopLogEntry> sink;
    private readonly DesktopLogLevel minimum;
    private readonly int maximumMessageLength;
    public DesktopLogger(Action<DesktopLogEntry> sink, DesktopLogLevel minimum = DesktopLogLevel.Information, int maximumMessageLength = 16384)
    {
        ArgumentNullException.ThrowIfNull(sink);
        if (!Enum.IsDefined(minimum)) throw new ArgumentOutOfRangeException(nameof(minimum));
        if (maximumMessageLength <= 0) throw new ArgumentOutOfRangeException(nameof(maximumMessageLength));
        (this.sink, this.minimum, this.maximumMessageLength) = (sink, minimum, maximumMessageLength);
    }
    public void Write(DesktopLogLevel level, string category, string message)
    {
        if (!Enum.IsDefined(level)) throw new ArgumentOutOfRangeException(nameof(level));
        if (level < minimum) return;
        ArgumentException.ThrowIfNullOrWhiteSpace(category);
        ArgumentNullException.ThrowIfNull(message);
        if (category.Length > 256 || message.Length > maximumMessageLength) throw new ArgumentException("The log entry exceeds the configured limit.");
        sink(new(DateTimeOffset.UtcNow, level, category, message));
    }
}
