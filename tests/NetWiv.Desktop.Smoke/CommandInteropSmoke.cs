using System.Collections.Concurrent;
using System.Text.Json;
using NetWiv;
using NetWiv.Platform.Desktop;

internal static class CommandInteropSmoke
{
    private static readonly ConcurrentDictionary<string, TaskCompletionSource> Finished = new();

    internal static int Run(bool isolation)
    {
        var result = 1;
        var builder = new Builder().UseRuntime(new DesktopRuntime()).UseEmbeddedAssets()
            .InvokeHandler("interop_upload", "interop_stream", "interop_wait", "interop_keys", "interop_failure")
            .RegisterCommand("interop_result", (context, args, _) =>
            {
                result = args.GetProperty("passed").GetBoolean() ? 0 : 1;
                Console.WriteLine((result == 0 ? "PASS " : "FAIL ") + "command interop " + args.GetProperty("stage").GetString());
                context.App.Exit(result);
                return ValueTask.FromResult(JsonValue.Null);
            });
        if (isolation) builder.UseEmbeddedConfig(resourceName: "interop-isolation.json");
        using var app = builder.Window("main", "NetWiv command interoperability", "command-interop.html").Build();
        using var watchdog = new Timer(_ => Environment.Exit(124), null, TimeSpan.FromSeconds(90), Timeout.InfiniteTimeSpan);
        app.Run();
        return result;
    }

    [Command("interop_upload")]
    public static JsonElement Upload(JsonElement metadata, [Body] ReadOnlyMemory<byte> content)
    {
        if (metadata.GetProperty("name").GetString() != "검사 이미지 😀.png" || content.Length != 12 * 1024 * 1024 ||
            content.Span.IndexOfAnyExcept((byte)173) >= 0) throw new InvokeException("Binary metadata or bytes changed.");
        return JsonValue.From(content.Length);
    }

    [Command("interop_stream")]
    public static async Task<JsonElement> Stream(string key, Channel channel, CancellationToken token)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!Finished.TryAdd(key, done)) throw new InvokeException("Duplicate stream.");
        try
        {
            using (channel)
            {
                channel.Send(JsonValue.From("started"));
                await Task.Delay(Timeout.Infinite, token);
            }
        }
        finally { done.TrySetResult(); }
        return JsonValue.Null;
    }

    [Command("interop_wait")]
    public static async Task<JsonElement> Wait(string key, string other, CancellationToken token)
    {
        await Finished[key].Task.WaitAsync(token);
        if (Finished[other].Task.IsCompleted) throw new InvokeException("Another stream was cancelled.");
        return JsonValue.Null;
    }

    [Command("interop_keys")]
    public static Dictionary<long, bool> Keys(Dictionary<long, bool> values) => values;

    [Command("interop_failure")]
    public static void Failure() => throw new InvokeException("expected stream failure");
}
