using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using NetWiv.Desktop;

/// <summary>Owned-window focus acquisition, distinct WK responders and programmatic re-entry.
/// No global input is injected; this does not establish physical keyboard, IME or drag acceptance.</summary>
internal static class MacFocusEntryChecks
{
    internal static int Run(bool waitForActivation = false)
    {
        var builder = DesktopApplication.CreateBuilder(new NetWiv.Desktop.MacOS.MacOSDesktopBackend());
        builder.ExitOnLastWindowClose = false;
        var reports = Channel.CreateBounded<OwnedProbe>(32);
        var focusEvents = Channel.CreateBounded<(string Window, bool Focused)>(32);
        builder.Endpoints.Add("focus-entry-report", MacFocusEntryJson.Default.FocusEntryProbe, MacFocusEntryJson.Default.Boolean,
            (probe, context, _) =>
            {
                Require(context.Origin.Scheme == "netwiv" && context.Origin.Host == "app"
                    && reports.Writer.TryWrite(new(context.WebViewId, context.WindowId, probe)), "Focus report lost document ownership.");
                return ValueTask.FromResult(true);
            });
        builder.Permissions.AllowLocal("focus-entry-report");
        using var app = builder.Build();
        Task? work = null;
        try { app.Run(session => { work = Check(session); return new ValueTask(work); }); }
        finally { if (work is not null) work.GetAwaiter().GetResult(); }
        Require(work is not null, "The focus entry fixture did not start.");
        if (waitForActivation)
            Console.WriteLine("ACTIVATION: user-activated owned window; background application activation remains unverified");
        Console.WriteLine("PASS: active owned-window/WK sibling focus, exact native responder ancestry, restored DOM selection and focus notifications");
        Console.WriteLine("PASS: unsupported directional entry rejects without changing the selected WK responder or document");
        Console.WriteLine("UNVERIFIED: physical keyboard delivery, IME, global focus arbitration and native drag/drop");
        return 0;

        async Task Check(DesktopSession session)
        {
            try
            {
                var first = await session.CreateWindowAsync(new()
                {
                    Id = "focus-entry-first", InitiallyFocused = false,
                    Title = waitForActivation ? "NetWiv Focus Check" : "NetWiv"
                }, Options());
                await Read(first.WebView, "ready");
                if (waitForActivation)
                {
                    var activated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    using var activation = first.Subscribe(change =>
                    {
                        if (change.Kind == WindowEventKind.FocusChanged && change.Snapshot.Focused)
                            activated.TrySetResult();
                    });
                    Console.WriteLine("READY: activate the owned 'NetWiv Focus Check' window within 90 seconds");
                    if ((await first.GetSnapshotAsync()).Focused) activated.TrySetResult();
                    await activated.Task.WaitAsync(TimeSpan.FromSeconds(90));
                }
                var second = await session.CreateWindowAsync(new() { Id = "focus-entry-second", InitiallyFocused = false }, Options());
                await Read(second.WebView, "ready");
                var left = await first.CreateWebViewAsync("focus-entry-left", Options(), new(0, 0, 220, 160));
                await Read(left, "ready");
                var right = await first.CreateWebViewAsync("focus-entry-right", Options(), new(240, 0, 220, 160));
                await Read(right, "ready");
                DesktopWebView[] views = [first.WebView, left, right, second.WebView];
                await Fence(session, first, requireNotKey: !waitForActivation);
                await first.FocusAsync();
                var mainRoot = await NativeRoot(first);
                await InspectAll(first.WebView, mainRoot);
                await Prepare(first.WebView);
                // Observe transfers after initial application activation has settled.
                // Startup may report a key window before the application becomes active.
                using var firstEvents = first.Subscribe(change => Observe(first, change));
                using var secondEvents = second.Subscribe(change => Observe(second, change));

                await left.FocusAsync();
                var leftRoot = await NativeRoot(first);
                Require(leftRoot != mainRoot, "Child entry retained the main WK responder.");
                await InspectAll(left, leftRoot);
                await Prepare(left);

                await right.FocusAsync();
                var rightRoot = await NativeRoot(first);
                Require(rightRoot != leftRoot && rightRoot != mainRoot, "Sibling entry retained another WK responder.");
                await InspectAll(right, rightRoot);
                await Prepare(right);

                await left.FocusAsync();
                await InspectAll(left, leftRoot, selection: true);

                await Fence(session, second, first);
                await second.FocusAsync();
                await WindowEvents(session, first, second);
                var secondRoot = await NativeRoot(second);
                Require(secondRoot != mainRoot && secondRoot != leftRoot && secondRoot != rightRoot, "Owned windows shared a WK responder.");
                await InspectAll(second.WebView, secondRoot);
                Require(!(await first.GetSnapshotAsync()).Focused && (await second.GetSnapshotAsync()).Focused,
                    "Window activation did not transfer between the two owned windows.");

                await Fence(session, first, second);
                await first.FocusAsync();
                await WindowEvents(session, second, first);
                await first.WebView.FocusAsync();
                await InspectAll(first.WebView, mainRoot, selection: true);

                await right.FocusAsync();
                await InspectAll(right, rightRoot, selection: true);
                foreach (var view in views)
                {
                    var capabilities = await view.GetInputCapabilitiesAsync();
                    Require(capabilities.HasFlag(WebViewInputCapabilities.Focus)
                        && !capabilities.HasFlag(WebViewInputCapabilities.FocusTraversal), "Unexpected directional-entry capability.");
                    foreach (var direction in new[] { WebViewFocusDirection.Next, WebViewFocusDirection.Previous })
                    {
                        try { await view.FocusAsync(direction); throw new InvalidOperationException("Unsupported directional entry succeeded."); }
                        catch (NotSupportedException) { }
                        Require(await NativeRoot(first) == rightRoot, "Rejected directional entry changed the native WK responder.");
                        await InspectAll(right, rightRoot, selection: true);
                    }
                }

                void Observe(DesktopWindow window, WindowEvent change)
                {
                    if (change.Kind == WindowEventKind.FocusChanged)
                        Require(focusEvents.Writer.TryWrite((window.Id, change.Snapshot.Focused)), "Unexpected focus event overflow.");
                }
                async Task InspectAll(DesktopWebView selected, nint expectedRoot, bool selection = false)
                {
                    var elapsed = System.Diagnostics.Stopwatch.StartNew();
                    while (true)
                    {
                        Require(await NativeRoot(selected.Parent) == expectedRoot, "Programmatic entry selected another native WK responder.");
                        var mismatches = new List<string>();
                        FocusEntryProbe? selectedProbe = null;
                        foreach (var view in views)
                        {
                            await view.EvaluateAsync("void this.focusEntry.snapshot('inspect');");
                            var probe = await Read(view, "inspect");
                            var expected = ReferenceEquals(view, selected);
                            if (probe.Focused != expected)
                                mismatches.Add($"view={view.Id} expected={expected} observed={probe.Focused}");
                            if (expected) selectedProbe = probe;
                        }
                        Require(await NativeRoot(selected.Parent) == expectedRoot, "The native WK responder changed during document focus observation.");
                        if (mismatches.Count == 0)
                        {
                            if (selection) AssertSelection(selectedProbe!);
                            return;
                        }
                        Require(elapsed.Elapsed < TimeSpan.FromSeconds(5), "WK document focus did not settle: " + string.Join("; ", mismatches));
                        await Task.Delay(20);
                    }
                }
                async Task<nint> NativeRoot(DesktopWindow window) => await session.Dispatcher.InvokeAsync(() =>
                    MacFocusResponder.ReadOwnedWkRoot(((INativeWindowHandle)window.Host).Handle));
            }
            finally { await session.StopAsync(); }
        }
        async Task Prepare(DesktopWebView view)
        {
            await view.EvaluateAsync("void this.focusEntry.prepare();");
            var probe = await Read(view, "prepared");
            Require(probe.Focused, "Selection preparation did not target the active WK document.");
            AssertSelection(probe);
        }
        async Task<FocusEntryProbe> Read(DesktopWebView view, string stage)
        {
            var owned = await reports.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Require(owned.View == view.Id && owned.Window == view.Parent.Id && owned.Probe.Stage == stage,
                "Unexpected focus probe source or stage.");
            return owned.Probe;
        }
        async Task Fence(DesktopSession session, DesktopWindow target, DesktopWindow? previous = null, bool requireNotKey = true)
        {
            await session.Dispatcher.InvokeAsync(() =>
            {
                // Check real AppKit state in the same turn that retires prior queued
                // notifications. A deferred native notification captures fresh native
                // state when published; it cannot supply a pre-transfer target=true.
                if (requireNotKey)
                    Require(!MacFocusResponder.IsKeyWindow(((INativeWindowHandle)target.Host).Handle), "Focus target was already the native key window before the transfer.");
                if (previous is not null)
                    Require(MacFocusResponder.IsKeyWindow(((INativeWindowHandle)previous.Host).Handle), "Previous owned window lost native key status before the transfer.");
                while (focusEvents.Reader.TryRead(out _)) { }
                return true;
            });
        }
        async Task WindowEvents(DesktopSession session, DesktopWindow previous, DesktopWindow target)
        {
            var remaining = new HashSet<(string Window, bool Focused)> { (previous.Id, false), (target.Id, true) };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (remaining.Count != 0)
            {
                var observed = await focusEvents.Reader.ReadAsync(timeout.Token);
                Require(remaining.Remove(observed), "Unexpected, duplicate or stale focus notification in the current transfer.");
            }
            await session.Dispatcher.InvokeAsync(() =>
            {
                Require(!MacFocusResponder.IsKeyWindow(((INativeWindowHandle)previous.Host).Handle)
                    && MacFocusResponder.IsKeyWindow(((INativeWindowHandle)target.Host).Handle), "Focus notifications do not match the current native key window.");
                Require(!focusEvents.Reader.TryRead(out _), "Additional focus notification followed the completed transfer.");
                return true;
            });
        }
    }
    private static void AssertSelection(FocusEntryProbe probe) => Require(probe.ActiveElement == "first"
        && probe.SelectionStart == 2 && probe.SelectionEnd == 4, "Programmatic entry lost the document's selected input range.");
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static WebViewOptions Options() => new()
    {
        Context = new BrowserContextOptions { Ephemeral = true }, LocalPath = "focus-entry.html",
        ResourceHandler = (request, _) => ValueTask.FromResult(request.Uri.AbsolutePath switch
        {
            "/netwiv-desktop.js" => new ResourceResponse(200, "text/javascript", MacIpcAssets.Sdk),
            var path when MacIpcAssets.Modules.TryGetValue(path, out var bytes) => new ResourceResponse(200, "text/javascript", bytes),
            "/focus-entry.html" => new ResourceResponse(200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(Page)),
            _ => new ResourceResponse(404, "text/plain", ReadOnlyMemory<byte>.Empty)
        })
    };
    private sealed record OwnedProbe(string View, string Window, FocusEntryProbe Probe);
    private const string Page = """
        <!doctype html><meta charset=utf-8><title>Owned WK focus entry</title>
        <input id=first value=abcdef aria-label="First synthetic input"><input id=last value=uvwxyz aria-label="Last synthetic input">
        <script type=module>
        import {connectDesktopClient,defineEndpoint} from '/netwiv-desktop.js';
        const client=await connectDesktopClient();
        const snapshot=stage=>{
          const node=document.activeElement;
          return client.invoke(defineEndpoint('focus-entry-report'),{stage,focused:document.hasFocus(),activeElement:node?.id??'',
            selectionStart:node?.selectionStart??null,selectionEnd:node?.selectionEnd??null});
        };
        window.focusEntry={snapshot,prepare(){const input=document.getElementById('first');input.focus();input.setSelectionRange(2,4);return snapshot('prepared');}};
        await snapshot('ready');
        </script>
        """;
}

internal sealed record FocusEntryProbe(string Stage, bool Focused, string ActiveElement, int? SelectionStart, int? SelectionEnd);
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(FocusEntryProbe))]
[JsonSerializable(typeof(bool))]
internal partial class MacFocusEntryJson : JsonSerializerContext;

/// <summary>Read-only public Objective-C selectors, always on the UI turn and on fixture-owned windows/views.</summary>
internal static partial class MacFocusResponder
{
    internal static bool IsKeyWindow(nint window) => window != 0 && SendBool(window, Selector("isKeyWindow"));
    internal static nint ReadOwnedWkRoot(nint window)
    {
        if (window == 0) throw new InvalidOperationException("The fixture window is closed.");
        var responder = Send(window, Selector("firstResponder"));
        var viewClass = Class("NSView");
        var wkClass = Class("WKWebView");
        if (responder == 0 || viewClass == 0 || wkClass == 0 || !IsKindOf(responder, Selector("isKindOfClass:"), viewClass)
            || Send(responder, Selector("window")) != window)
            throw new InvalidOperationException("The native first responder is not a view in the selected owned window.");
        for (var depth = 0; responder != 0 && depth < 64; depth++, responder = Send(responder, Selector("superview")))
            if (IsKindOf(responder, Selector("isKindOfClass:"), wkClass)) return responder;
        throw new InvalidOperationException("The native first responder has no WKWebView ancestor.");
    }
    [LibraryImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_getClass", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint Class(string name);
    [LibraryImport("/usr/lib/libobjc.A.dylib", EntryPoint = "sel_registerName", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint Selector(string name);
    [LibraryImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static partial nint Send(nint receiver, nint selector);
    [LibraryImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static partial bool SendBool(nint receiver, nint selector);
    [LibraryImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static partial bool IsKindOf(nint receiver, nint selector, nint expectedClass);
}
