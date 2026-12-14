using System.Collections.Frozen;
using System.Reflection;
using System.Text;

namespace NetWiv.Desktop.Assets;

public sealed partial class AssetBundle
{
    private DevelopmentSource? development;

    internal static string ParseDevelopmentSignal(ReadOnlySpan<char> input)
    {
        var value = input.Trim();
        if (!value.StartsWith("css:", StringComparison.Ordinal) && !value.StartsWith("reload:", StringComparison.Ordinal)) return "";
        var id = value[(value.IndexOf(':') + 1)..];
        foreach (var c in id)
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')) return "";
        return id.IsEmpty ? "" : value.ToString();
    }

    void IDevelopmentAssets.Observe(Func<bool, ValueTask<bool>> refresh, CancellationToken lifetime)
        => development?.Observe(this, refresh, lifetime);

    // Development only. The CLI watches the source tree, coalesces writes and
    // replaces one small signal file. No request path is ever opened on disk.
    private sealed class DevelopmentSource(string root, string output, string signal, AssetBundleOptions options)
    {
        private readonly Dictionary<Func<bool, ValueTask<bool>>, CancellationToken> views = [];
        private readonly string signalDirectory = Path.GetDirectoryName(signal)!;
        private string last = "";

        internal static DevelopmentSource? TryCreate(string output, AssetBundleOptions options)
        {
            if (!IDevelopmentAssets.Enabled ||
                !string.Equals(output, Path.Combine(AppContext.BaseDirectory, "wwwroot"),
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ||
                File.Exists(Path.Combine(AppContext.BaseDirectory, "netwiv.deployment.json")) ||
                File.Exists(Path.Combine(AppContext.BaseDirectory, "app.deployment.json"))) return null;
            var assets = Environment.GetEnvironmentVariable("NETWIV_DEV_ASSETS");
            var signal = Environment.GetEnvironmentVariable("NETWIV_DEV_ASSET_SIGNAL");
            if (string.IsNullOrEmpty(assets) || !Path.IsPathFullyQualified(assets) ||
                string.IsNullOrEmpty(signal) || !Path.IsPathFullyQualified(signal) || !File.Exists(signal)) return null;
            RejectLink(Path.GetDirectoryName(signal)!);
            RejectLink(signal);
            return new DevelopmentSource(Path.GetFullPath(assets), output, Path.GetFullPath(signal), options);
        }

        internal AssetBundle Read(FrozenDictionary<string, AssetFile>? previous = null)
        {
            if (Assembly.GetEntryAssembly()?.GetName().Name is not { Length: > 0 } assembly ||
                Path.GetFileName(assembly) != assembly) return ReadDirectory(root, options, previous: previous);
            var name = assembly + ".styles.css";
            var style = Path.Combine(output, name);
            if (!File.Exists(style) || File.Exists(Path.Combine(root, name))) style = null;
            else CheckDirectory(output);
            return ReadDirectory(root, options, style, previous);
        }

        internal void Observe(AssetBundle bundle, Func<bool, ValueTask<bool>> refresh, CancellationToken lifetime)
        {
            lock (views)
            {
                views.Add(refresh, lifetime);
                // A long-lived polling loop must not retain the first view's execution context.
                if (views.Count == 1)
                    ThreadPool.UnsafeQueueUserWorkItem(static source => _ = source.development!.RunAsync(source),
                        bundle, preferLocal: false);
            }
        }

        private async Task RunAsync(AssetBundle bundle)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(125));
            bool reported = false;
            while (await timer.WaitForNextTickAsync().ConfigureAwait(false))
            {
                lock (views)
                {
                    foreach (var pair in views)
                        if (pair.Value.IsCancellationRequested) views.Remove(pair.Key);
                    if (views.Count == 0) return;
                }

                try
                {
                    var current = ReadSignal();
                    if (current.Length == 0 || current == last) continue;
                    var files = Read(bundle._files)._files;
                    // File watcher hints can include editor temp files or omit earlier changes.
                    var action = Classify(bundle._files, files);
                    if (ReadSignal() != current) continue;
                    reported = false;
                    bool delivered = action == "noop";
                    if (!delivered)
                    {
                        bundle._files = files;
                        Func<bool, ValueTask<bool>>[] targets;
                        lock (views) targets = views.Keys.ToArray();
                        foreach (var target in targets)
                        {
                            try { delivered |= await target(action == "css").ConfigureAwait(false); }
                            catch (Exception error) { Console.Error.WriteLine("Asset refresh skipped: " + error.Message); }
                        }
                    }
                    last = current;
                    if (delivered) Acknowledge(action + current[current.IndexOf(':')..]);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
                {
                    if (!reported) Console.Error.WriteLine("Cannot apply development assets: " + error.Message);
                    reported = true;
                    await Task.Delay(500).ConfigureAwait(false);
                }
            }
        }

        private static string Classify(FrozenDictionary<string, AssetFile> before, FrozenDictionary<string, AssetFile> after)
        {
            var action = "noop";
            // ReadDirectory shares the exact same object only for byte-identical files.
            foreach (var file in after.Values)
            {
                if (before.TryGetValue(file.Path, out var previous) && ReferenceEquals(previous, file)) continue;
                if (!file.Path.EndsWith(".css", StringComparison.OrdinalIgnoreCase)) return "reload";
                action = "css";
            }
            foreach (var key in before.Keys)
            {
                if (after.ContainsKey(key)) continue;
                if (!key.EndsWith(".css", StringComparison.OrdinalIgnoreCase)) return "reload";
                action = "css";
            }
            return action;
        }

        private string ReadSignal()
        {
            if (!File.Exists(signal)) return "";
            // macOS temporary paths may have a system symlink above the CLI-owned directory.
            RejectLink(signalDirectory);
            RejectLink(signal);
            using var stream = new FileStream(signal, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
            var length = stream.Length;
            if (length is <= 0 or > 128) return "";
            Span<byte> data = stackalloc byte[(int)length];
            stream.ReadExactly(data);
            Span<char> text = stackalloc char[128];
            ReadOnlySpan<char> value = text[..Encoding.UTF8.GetChars(data, text)].Trim();
            if (value.SequenceEqual(last)) return last;
            return ParseDevelopmentSignal(value);
        }

        private void Acknowledge(string current)
        {
            RejectLink(signalDirectory);
            var temporary = signal + "." + Guid.NewGuid().ToString("N");
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    stream.Write(Encoding.UTF8.GetBytes(current));
                File.Move(temporary, signal + ".applied", true);
            }
            finally { File.Delete(temporary); }
        }
    }
}
