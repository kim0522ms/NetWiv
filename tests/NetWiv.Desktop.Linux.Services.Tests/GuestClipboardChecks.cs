using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using NetWiv.Desktop;
using NetWiv.Desktop.Bindings;
using NetWiv.Desktop.Linux;
using NetWiv.Desktop.Services;

internal static partial class GuestClipboardChecks
{
    private const string First = "<b>Synthetic guest 한국어 A</b>";
    private const string Second = "<i>Synthetic guest 🧪 B</i>";
    private const string Final = "<u>Synthetic guest C</u>";

    internal static bool TryRun(string[] arguments)
    {
        if (arguments is not ["--synthetic-guest-clipboard"]) return false;
        if (Environment.GetEnvironmentVariable("NETWIV_TEST_OWNED_X11") != "1" || Environment.GetEnvironmentVariable("GDK_BACKEND") != "x11")
            throw new InvalidOperationException("The HTML clipboard fixture requires the owned private X11 display.");
        var display = XOpenDisplay(null);
        if (display == 0) throw new InvalidOperationException("The owned X11 display is unavailable.");
        try { Run(display); }
        finally { XCloseDisplay(display); }
        return true;
    }

    private static void Run(nint display)
    {
        var backend = new LinuxDesktopBackend();
        var builder = DesktopApplication.CreateBuilder(backend);
        var createdWriters = 0;
        var bindings = new DesktopGuestBindings(new()
        {
            CreateServices = dispatcher => { createdWriters++; return new LinuxDesktopServices(dispatcher); }
        });
        bindings.Register(builder.Endpoints); builder.Lifecycles.Add(bindings);
        var phases = Channel.CreateBounded<string>(8);
        builder.Endpoints.Add("synthetic.clipboard.phase", ClipboardGuestJson.Default.String, ClipboardGuestJson.Default.String,
            (phase, _, _) => { if (!phases.Writer.TryWrite(phase)) throw new InvalidOperationException("Unexpected guest clipboard phase overflow."); return ValueTask.FromResult(phase); });
        foreach (var endpoint in new[] { "desktop.clipboard.writeHtml", "desktop.clipboard.clear", "synthetic.clipboard.phase" }) builder.Permissions.AllowLocal(endpoint);
        using var app = builder.Build();
        Exception? failure = null;
        var completed = false;
        var clipboardAtom = XInternAtom(display, "CLIPBOARD", 0);
        app.Run(async session =>
        {
            LinuxDesktopServices? observer = null;
            try
            {
                observer = await session.Dispatcher.InvokeAsync(() => new LinuxDesktopServices(session.Dispatcher));
                if (observer.DisplayBackend != "GdkX11Display") throw new InvalidOperationException("The clipboard fixture did not use X11.");
                var window = await session.CreateWindowAsync(new() { Id = "guest-clipboard", Title = "Synthetic guest clipboard" },
                    new WebViewOptions { LocalPath = "clipboard.html", ResourceHandler = Resource });
                await Phase("written");
                // Never request clipboard contents until the authenticated guest confirms our own write.
                if (await observer.ReadClipboardHtmlAsync() != First) throw new InvalidOperationException("The guest HTML selection vanished when its endpoint returned.");
                await window.NavigateAsync(new Uri("netwiv://app/after.html"));
                await Phase("reconnected");
                if (await observer.ReadClipboardHtmlAsync() != First) throw new InvalidOperationException("Creator navigation cleared committed guest HTML.");
                await window.WebView.EvaluateAsync("void this.syntheticWrite(" + Quote(Second) + ",'replaced');");
                await Phase("replaced");
                if (await observer.ReadClipboardHtmlAsync() != Second) throw new InvalidOperationException("Replacing guest HTML did not replace the native selection.");
                await window.WebView.EvaluateAsync("void this.syntheticClear();");
                await Phase("cleared");
                if (await observer.ReadClipboardHtmlAsync() is not null) throw new InvalidOperationException("Clearing the guest's own HTML selection failed.");
                await window.WebView.EvaluateAsync("void this.syntheticWrite(" + Quote(Final) + ",'final');");
                await Phase("final");
                if (await observer.ReadClipboardHtmlAsync() != Final || XGetSelectionOwner(display, clipboardAtom) == 0 || createdWriters != 1)
                    throw new InvalidOperationException("The binding did not retain one live native HTML writer until application stop.");
                completed = true;
            }
            catch (Exception error) { failure = error; }
            finally
            {
                try { if (observer is not null) await observer.DisposeAsync(); }
                catch (Exception error) { failure ??= error; }
                await session.StopAsync();
            }
        });
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
        if (!completed || XGetSelectionOwner(display, clipboardAtom) != 0 || !backend.IsNativeStateReleased || LinuxWindow.CallbackRootCount != 0)
            throw new InvalidOperationException("Guest clipboard stop retained its native selection, backend owner or callback roots.");

        async Task Phase(string expected)
        {
            var actual = await phases.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            if (actual != expected) throw new InvalidOperationException("Unexpected guest clipboard phase: " + actual);
        }
    }

    internal static async Task VerifyAsync()
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("The clipboard fixture has no executable.");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(executable) == "dotnet") start.ArgumentList.Add(Path.GetFullPath(Environment.GetCommandLineArgs()[0]));
        start.ArgumentList.Add("--synthetic-guest-clipboard"); start.Environment.Remove("NETWIV_TEST_PRIVATE_DBUS_CHILD");
        using var child = Process.Start(start) ?? throw new InvalidOperationException("The guest clipboard child did not start.");
        try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)); }
        catch { if (!child.HasExited) child.Kill(); throw; }
        if (child.ExitCode != 0) throw new InvalidOperationException("The native guest clipboard lifecycle child failed.");
    }

    private static string Quote(string value) => JsonSerializer.Serialize(value, ClipboardGuestJson.Default.String);
    private static ValueTask<ResourceResponse> Resource(NetWiv.Desktop.ResourceRequest request, CancellationToken token)
    {
        var path = request.Uri.AbsolutePath;
        if (path == "/netwiv-desktop.js") return ValueTask.FromResult(new ResourceResponse(200, "text/javascript", Sdk("")));
        if (path.StartsWith("/netwiv-desktop/", StringComparison.Ordinal) && path[16..] is "index.js" or "streams.js" or "uploads.js" or "desktop.js" or "extensions.js")
            return ValueTask.FromResult(new ResourceResponse(200, "text/javascript", Sdk("." + path[16..])));
        var script = """
            import {connectDesktopClient,defineEndpoint} from '/netwiv-desktop.js';
            const actual=window;
            const client=await connectDesktopClient();
            const phase=value=>client.invoke(defineEndpoint('synthetic.clipboard.phase'),value);
            actual.syntheticWrite=async(text,next)=>{try{await client.invoke(defineEndpoint('desktop.clipboard.writeHtml'),{text});await phase(next);}catch(e){await phase('error:'+String(e));}};
            actual.syntheticClear=async()=>{try{await client.invoke(defineEndpoint('desktop.clipboard.clear'),{});await phase('cleared');}catch(e){await phase('error:'+String(e));}};
            """;
        script += path == "/clipboard.html" ? "await actual.syntheticWrite(" + Quote(First) + ",'written');" : "await phase('reconnected');";
        return ValueTask.FromResult(new ResourceResponse(200, "text/html", Encoding.UTF8.GetBytes("<!doctype html><meta charset=utf-8><script type=module>" + script + "</script>")));
    }
    private static ReadOnlyMemory<byte> Sdk(string suffix)
    {
        using var stream = typeof(GuestClipboardChecks).Assembly.GetManifestResourceStream("NetWiv.Desktop.SDK" + suffix)
            ?? throw new InvalidOperationException("The synthetic clipboard SDK module was not embedded.");
        using var bytes = new MemoryStream(); stream.CopyTo(bytes); return bytes.ToArray();
    }
    [LibraryImport("libX11.so.6", StringMarshalling = StringMarshalling.Utf8)] private static partial nint XOpenDisplay(string? name);
    [LibraryImport("libX11.so.6")] private static partial int XCloseDisplay(nint display);
    [LibraryImport("libX11.so.6", StringMarshalling = StringMarshalling.Utf8)] private static partial nuint XInternAtom(nint display, string name, int onlyIfExists);
    [LibraryImport("libX11.so.6")] private static partial nuint XGetSelectionOwner(nint display, nuint selection);
}
[JsonSerializable(typeof(string))]
internal partial class ClipboardGuestJson : JsonSerializerContext;
