using System.Globalization;
using System.Text;

namespace NetWiv.Desktop.Extensions;

public enum ConsoleLogTarget { StandardOutput, StandardError }
public static class DesktopLogOutputs
{
    public static Action<DesktopLogEntry> Console(ConsoleLogTarget target)
    {
        if (!Enum.IsDefined(target)) throw new ArgumentOutOfRangeException(nameof(target));
        return entry => (target == ConsoleLogTarget.StandardOutput ? System.Console.Out : System.Console.Error).WriteLine(Format(entry));
    }
    public static Action<DesktopLogEntry> Combine(params Action<DesktopLogEntry>[] outputs)
    {
        ArgumentNullException.ThrowIfNull(outputs);
        var snapshot = outputs.ToArray();
        if (snapshot.Any(output => output is null)) throw new ArgumentException("An output cannot be null.", nameof(outputs));
        return entry =>
        {
            List<Exception>? errors = null;
            foreach (var output in snapshot)
            {
                try { output(entry); } catch (Exception error) { (errors ??= []).Add(error); }
            }
            if (errors is not null) throw new AggregateException("A selected logging output failed.", errors);
        };
    }
    internal static string Format(DesktopLogEntry entry) => entry.Timestamp.ToString("O", CultureInfo.InvariantCulture) + " " + entry.Level + " "
        + Escape(entry.Category) + " " + Escape(entry.Message);
    private static string Escape(string value) => value.Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal);
}

/// <summary>Optional app logging output. Writes only caller-provided entries and retains a host-bounded number of rotations.</summary>
public sealed class RotatingFileLogOutput : IDisposable
{
    private readonly ScopedFileSystem files;
    private readonly string path;
    private readonly int maximumBytes;
    private readonly int retainedFiles;
    private readonly object gate = new();
    private bool disposed;
    public RotatingFileLogOutput(ScopedFileSystem files, string path, int maximumBytes = 1024 * 1024, int retainedFiles = 3)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (maximumBytes <= 0 || maximumBytes > files.MaximumBytes || retainedFiles < 0 || retainedFiles > 100)
            throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        files.Resolve(path, FilePermissions.Write);
        for (var index = 0; index <= retainedFiles; index++)
        {
            var existing = files.Resolve(index == 0 ? path : path + "." + index.ToString(CultureInfo.InvariantCulture), FilePermissions.Write);
            if (File.Exists(existing) && new FileInfo(existing).Length > maximumBytes) throw new IOException("An existing log exceeds the selected file bound.");
        }
        (this.files, this.path, this.maximumBytes, this.retainedFiles) = (files, path, maximumBytes, retainedFiles);
    }
    public void Write(DesktopLogEntry entry)
    {
        var bytes = Encoding.UTF8.GetBytes(DesktopLogOutputs.Format(entry) + Environment.NewLine);
        if (bytes.Length > maximumBytes) throw new IOException("The log entry exceeds the selected file bound.");
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var full = files.Resolve(path, FilePermissions.Write);
            if (File.Exists(full) && new FileInfo(full).Length > maximumBytes) throw new IOException("An existing log exceeds the selected file bound.");
            if (File.Exists(full) && new FileInfo(full).Length + bytes.Length > maximumBytes) Rotate();
            using var stream = files.Open(path, FileMode.Append, FileAccess.Write);
            stream.WriteAsync(bytes).GetAwaiter().GetResult();
        }
    }
    private void Rotate()
    {
        if (retainedFiles == 0) { files.DeleteFile(path); return; }
        files.DeleteFile(path + "." + retainedFiles.ToString(CultureInfo.InvariantCulture));
        for (var index = retainedFiles - 1; index >= 1; index--)
        {
            var source = path + "." + index.ToString(CultureInfo.InvariantCulture);
            if (File.Exists(files.Resolve(source, FilePermissions.Write))) files.MoveFile(source, path + "." + (index + 1).ToString(CultureInfo.InvariantCulture));
        }
        files.MoveFile(path, path + ".1");
    }
    public void Dispose() { lock (gate) disposed = true; }
}
