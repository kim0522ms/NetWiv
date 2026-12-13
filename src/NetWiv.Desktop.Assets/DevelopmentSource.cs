using System.Reflection;
using System.Text;

namespace NetWiv.Desktop.Assets;

public sealed partial class AssetBundle
{
    private DevelopmentSource? development;

    void IDevelopmentAssets.Observe(Func<bool, ValueTask<bool>> refresh, CancellationToken lifetime)
        => development?.Observe(this, refresh, lifetime);

    // Development only. The CLI watches the source tree, coalesces writes and
    // replaces one small signal file. No request path is ever opened on disk.
    private sealed class DevelopmentSource(string root, string output, string signal, AssetBundleOptions options)
    {
        private readonly Dictionary<Func<bool, ValueTask<bool>>, CancellationToken> views = [];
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

        internal AssetBundle Read()
        {
            if (Assembly.GetEntryAssembly()?.GetName().Name is not { Length: > 0 } assembly ||
                Path.GetFileName(assembly) != assembly) return ReadDirectory(root, options);
            var name = assembly + ".styles.css";
            var style = Path.Combine(output, name);
            if (!File.Exists(style) || File.Exists(Path.Combine(root, name))) style = null;
            else CheckDirectory(output);
            return ReadDirectory(root, options, style);
        }

        internal void Observe(AssetBundle bundle, Func<bool, ValueTask<bool>> refresh, CancellationToken lifetime)
        {
            lock (views)
            {
                views.Add(refresh, lifetime);
                if (views.Count == 1) _ = Task.Run(() => RunAsync(bundle));
            }
        }

        private async Task RunAsync(AssetBundle bundle)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(125));
            bool reported = false;
            while (await timer.WaitForNextTickAsync().ConfigureAwait(false))
            {
                Func<bool, ValueTask<bool>>[] targets;
                lock (views)
                {
                    foreach (var pair in views)
                        if (pair.Value.IsCancellationRequested) views.Remove(pair.Key);
                    if (views.Count == 0) return;
                    targets = views.Keys.ToArray();
                }

                try
                {
                    var current = ReadSignal();
                    if (current.Length == 0 || current == last) continue;
                    var files = Read()._files;
                    // File watcher hints can include editor temp files or omit earlier changes.
                    var action = Classify(bundle._files, files);
                    if (ReadSignal() != current) continue;
                    reported = false;
                    bool delivered = action == "noop";
                    if (!delivered)
                    {
                        bundle._files = files;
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

        private static string Classify(IReadOnlyDictionary<string, AssetFile> before, IReadOnlyDictionary<string, AssetFile> after)
        {
            var action = "noop";
            foreach (var key in before.Keys.Union(after.Keys, StringComparer.Ordinal))
            {
                if (before.TryGetValue(key, out var previous) && after.TryGetValue(key, out var next) &&
                    previous.Content.Span.SequenceEqual(next.Content.Span)) continue;
                if (!key.EndsWith(".css", StringComparison.OrdinalIgnoreCase)) return "reload";
                action = "css";
            }
            return action;
        }

        private string ReadSignal()
        {
            if (!File.Exists(signal)) return "";
            // macOS temporary paths may have a system symlink above the CLI-owned directory.
            RejectLink(Path.GetDirectoryName(signal)!);
            RejectLink(signal);
            using var stream = new FileStream(signal, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length is <= 0 or > 128) return "";
            Span<byte> data = stackalloc byte[(int)stream.Length];
            stream.ReadExactly(data);
            var value = Encoding.UTF8.GetString(data).Trim();
            if (!value.StartsWith("css:", StringComparison.Ordinal) && !value.StartsWith("reload:", StringComparison.Ordinal)) return "";
            var id = value[(value.IndexOf(':') + 1)..];
            return id.Length > 0 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ? value : "";
        }

        private void Acknowledge(string current)
        {
            RejectLink(Path.GetDirectoryName(signal)!);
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
