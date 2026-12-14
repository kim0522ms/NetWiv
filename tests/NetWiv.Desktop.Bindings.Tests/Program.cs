using System.Collections.Concurrent;
using System.Text.Json;
using NetWiv.Desktop;
using NetWiv.Desktop.Bindings;
using NetWiv.Desktop.Services;

var groups = 0;
Run(false, false, async (backend, _) =>
{
    var result = await backend.Invoke("main", "desktop.app.info", "{}");
    Check(!result.GetProperty("ok").GetBoolean(), "Registration must not grant permission.");
    var relay = backend.Session.CreateInvokeAuthorization("relay");
    using var input = JsonDocument.Parse("{}");
    try
    {
        await backend.Session.InvokeAsync(relay, "desktop.app.info", input.RootElement);
        throw new Exception("A backend grant exposed a document binding.");
    }
    catch (UnauthorizedAccessException) { }
    Check(!(await backend.Invoke("main", "desktop.window.focusable", "{\"value\":false}")).GetProperty("ok").GetBoolean()
        && backend.Hosts["main"].FocusableMutations == 0, "Focusability registration granted itself native mutation authority.");
});
Passed("desktop bindings deny unspecified grants");

Run(true, false, async (backend, _) =>
{
    var own = await backend.Invoke("main", "desktop.window.title", "{\"title\":\"Owned\"}");
    Check(own.GetProperty("ok").GetBoolean() && backend.Hosts["main"].Title == "Owned", "Own window mutation failed.");
    var forged = await backend.Invoke("main", "desktop.window.title", "{\"title\":\"Forged\",\"windowId\":\"other\"}");
    Check(!forged.GetProperty("ok").GetBoolean() && backend.Hosts["other"].Title != "Forged", "Forged window target changed another window.");
    var unknown = await backend.Invoke("main", "desktop.app.info", "{\"windowId\":\"other\"}");
    Check(!unknown.GetProperty("ok").GetBoolean(), "Undeclared authority arguments must be rejected.");
});
Passed("own-window targeting and forged argument rejection");

Run(true, true, async (backend, _) =>
{
    var granted = await backend.Invoke("main", "desktop.window.title", "{\"title\":\"Granted\",\"windowId\":\"other\"}");
    Check(granted.GetProperty("ok").GetBoolean() && backend.Hosts["other"].Title == "Granted", "Configured cross-window grant failed.");
    var reverse = await backend.Invoke("other", "desktop.window.title", "{\"title\":\"Reverse\",\"windowId\":\"main\"}");
    Check(!reverse.GetProperty("ok").GetBoolean(), "A directional allowlist became symmetric.");
});
Passed("explicit directional window scope");

Run(true, false, async (backend, _) =>
{
    await backend.SendThenNavigate("main", "desktop.window.title", "{\"title\":\"Stale mutation\"}");
    var fence = await backend.Invoke("main", "desktop.app.info", "{}");
    Check(fence.GetProperty("ok").GetBoolean() && backend.Hosts["main"].Title != "Stale mutation",
        "A revoked document changed native state after its endpoint was admitted.");
});
Passed("queued native mutation rechecks document authority");

Run(true, false, async (backend, _) =>
{
    await backend.Session.GetWindow("main").CreateWebViewAsync("child", new(), new(0, 0, 32, 32));
    var child = backend.LastChild!;
    await backend.ActivateView(child);
    var image = await backend.Invoke("main", "desktop.image.create", "{\"width\":1,\"height\":1,\"rgba\":\"AAAAAA==\"}");
    var token = image.GetProperty("value").GetProperty("token").GetString()!;
    var borrowed = await backend.InvokeView(child, "desktop.image.info", Resource(token));
    Check(!borrowed.GetProperty("ok").GetBoolean(), "A child WebView borrowed its parent's resource token.");
    var navigate = await backend.InvokeView(child, "desktop.webview.navigate", "{\"url\":\"https://example.invalid/child\"}");
    Check(navigate.GetProperty("ok").GetBoolean() && child.NavigatedTo?.AbsolutePath == "/child"
        && backend.Hosts["main"].NavigatedTo is null, "A child default-target request navigated its parent.");
});
Passed("child WebView identity isolates resources and default navigation");

Run(true, false, async (backend, services) =>
{
    var created = await backend.Invoke("main", "desktop.image.create", "{\"width\":1,\"height\":1,\"rgba\":\"AQIDBA==\"}");
    var token = created.GetProperty("value").GetProperty("token").GetString()!;
    Check(token.Length == 64 && !long.TryParse(token, out _), "Resources must use opaque nonnumeric tokens.");
    var borrowed = await backend.Invoke("other", "desktop.image.info", Resource(token));
    Check(!borrowed.GetProperty("ok").GetBoolean(), "A token crossed document ownership.");
    var pixels = await backend.Binary("main", "desktop.image.pixels", Resource(token));
    Check(pixels.SequenceEqual(new byte[] { 1, 2, 3, 4 }), "Binary image output changed bytes.");
    await backend.Invoke("main", "desktop.resource.close", Resource(token));
    var closed = await backend.Invoke("main", "desktop.image.info", Resource(token));
    Check(!closed.GetProperty("ok").GetBoolean(), "A closed token remained usable.");
    var invalid = await backend.Invoke("main", "desktop.image.create", "{\"width\":2,\"height\":1,\"rgba\":\"AQIDBA==\"}");
    Check(!invalid.GetProperty("ok").GetBoolean(), "Invalid image dimensions were accepted.");
    var tray = await backend.Invoke("main", "desktop.tray.create", "{\"tooltip\":\"Owned\"}");
    var trayToken = tray.GetProperty("value").GetProperty("token").GetString()!;
    await backend.Invoke("main", "desktop.resource.close", Resource(trayToken));
    Check(services.Single().Disposed && services.Single().Tray.Disposed, "Explicit close did not release native owners.");
    var next = await backend.Invoke("main", "desktop.tray.create", "{\"tooltip\":\"Navigation\"}");
    var oldToken = next.GetProperty("value").GetProperty("token").GetString()!;
    await backend.Activate("main");
    await backend.OnUi(() => Check(services.Last().Disposed && services.Last().Tray.Disposed, "Navigation did not dispose resources."));
    var stale = await backend.Invoke("main", "desktop.tray.update", "{\"token\":\"" + oldToken + "\",\"tooltip\":\"Stale\"}");
    Check(!stale.GetProperty("ok").GetBoolean(), "A token crossed document epochs.");
});
Passed("opaque resource scope, binary bytes, close and navigation disposal");

Run(true, false, async (backend, services) =>
{
    for (var index = 0; index < 128; index++)
    {
        var created = await backend.Invoke("main", "desktop.image.create", "{\"width\":1,\"height\":1,\"rgba\":\"AAAAAA==\"}");
        Check(created.GetProperty("ok").GetBoolean(), "The resource limit rejected an in-bound allocation.");
    }
    var rejected = await backend.Invoke("main", "desktop.tray.create", "{\"tooltip\":\"Limit\"}");
    Check(!rejected.GetProperty("ok").GetBoolean() && services.Single().Disposed,
        "Rejected resource creation leaked its native owner.");
});
Passed("bounded resource admission disposes failed native creation");

Run(true, false, async (backend, services) =>
{
    var created = await backend.Invoke("main", "desktop.tray.create", "{\"tooltip\":\"Stream\"}");
    var resource = Resource(created.GetProperty("value").GetProperty("token").GetString()!);
    var id = await backend.OpenStream("main", "desktop.tray.events", resource);
    await backend.AfterUiTurn(() => services.Single().Tray.HandlerCount == 1);
    await backend.Cancel("main", id);
    await backend.AfterUiTurn(() => services.Single().Tray.HandlerCount == 0);
    await backend.OpenStream("main", "desktop.tray.events", resource);
    await backend.AfterUiTurn(() => services.Single().Tray.HandlerCount == 1);
    await backend.OnUi(() => { services.Single().Tray.Trigger(); services.Single().Tray.Trigger(); });
    await backend.NextItem();
    await backend.NextItem();
    await backend.Invoke("main", "desktop.resource.close", resource);
    Check(services.Single().Tray.HandlerCount == 0, "Resource close retained native handlers while stream credit was exhausted.");
    var second = await backend.Invoke("main", "desktop.tray.create", "{\"tooltip\":\"Navigation stream\"}");
    await backend.OpenStream("main", "desktop.tray.events", Resource(second.GetProperty("value").GetProperty("token").GetString()!));
    await backend.AfterUiTurn(() => services.Last().Tray.HandlerCount == 1);
    await backend.Activate("main");
    // Stream cancellation can detach the handler before the UI processes document revocation.
    await backend.OnUi(() =>
    {
        Check(services.Last().Tray.HandlerCount == 0, "Navigation retained native tray handlers.");
        Check(services.All(service => service.Disposed), "Navigation did not dispose the event resource owner.");
    });
});
Passed("cancelled and revoked event streams detach native handlers");

Run(true, false, async (backend, services) =>
{
    var created = await backend.Invoke("main", "desktop.menu.create", """
        {"items":[{"id":"file","text":"File","enabled":false,"children":[
          {"id":"open","text":"Open","shortcut":{"key":"O","modifiers":"Primary"}}]}]}
        """);
    var token = created.GetProperty("value").GetProperty("token").GetString()!;
    var attached = await backend.Invoke("main", "desktop.menu.attach", Resource(token));
    Check(attached.GetProperty("ok").GetBoolean(), "The test menu did not attach.");
    await backend.OnUi(() =>
    {
        var menu = services.Single().Driver.Attachments.Single().Menu;
        Check(!menu.Items.Single().Options.Enabled && menu.Shortcuts.Count == 0,
            "Disabled submenu state or its accelerator scope was lost by the guest DTO mapping.");
    });
    var invalid = await backend.Invoke("main", "desktop.menu.create", "{\"items\":[{\"id\":\"submenu\",\"text\":\"Invalid\",\"checked\":true,\"children\":[]}]}");
    Check(!invalid.GetProperty("ok").GetBoolean() && services.Last().Disposed,
        "An unsupported submenu state succeeded or leaked its owner.");
});
Passed("disabled submenu state and unsupported submenu validation");

Run(true, false, async (backend, services) =>
{
    var capabilities = await backend.Invoke("main", "desktop.app.capabilities", "{}");
    Check((capabilities.GetProperty("value").GetProperty("capabilities").GetInt32() & 3) == 3
        && !capabilities.GetProperty("value").GetProperty("canRestart").GetBoolean(), "Application capability query was inaccurate.");
    var monitors = await backend.Invoke("main", "desktop.app.monitors", "{}");
    Check(monitors.GetProperty("value")[0].GetProperty("scaleFactor").GetDouble() == 1.5, "Monitor data did not preserve DPI.");
    await backend.Invoke("main", "desktop.app.hide", "{}"); Check(!backend.Visible, "Application hide did not reach the host.");
    await backend.Invoke("main", "desktop.app.show", "{}"); Check(backend.Visible, "Application show did not reach the host.");
    var unsupported = await backend.Invoke("main", "desktop.app.restart", "{}");
    Check(!unsupported.GetProperty("ok").GetBoolean(), "Unconfigured restart succeeded.");
    var forged = await backend.Invoke("main", "desktop.app.restart", "{\"executablePath\":\"untrusted.exe\",\"arguments\":[\"untrusted\"]}");
    Check(forged.GetProperty("error").GetProperty("code").GetString() == "invalid_arguments",
        "The restart endpoint accepted guest-controlled process configuration.");
    var supportedData = await backend.Invoke("main", "desktop.webview.browsingData", "{}");
    Check(supportedData.GetProperty("value").GetInt32() == 3, "Browsing data capability was incorrect.");
    await backend.Invoke("main", "desktop.webview.clearBrowsingData", "{\"kinds\":2}");
    Check(backend.Hosts["main"].ClearedData == BrowsingDataKinds.Cache, "Browsing data deletion did not reach the authenticated WebView.");
    var denied = await backend.Invoke("main", "desktop.webview.clearBrowsingData", "{\"kinds\":15}");
    Check(!denied.GetProperty("ok").GetBoolean() && backend.Hosts["main"].ClearedData == BrowsingDataKinds.Cache,
        "Unsupported browsing data kinds mutated the host.");
    var tray = await backend.Invoke("main", "desktop.tray.create", "{\"tooltip\":\"Rectangle\"}");
    var rectangle = await backend.Invoke("main", "desktop.tray.rectangle", Resource(tray.GetProperty("value").GetProperty("token").GetString()!));
    Check(rectangle.GetProperty("value").GetProperty("size").GetProperty("width").GetInt32() == 16, "Tray rectangle lost physical coordinates.");
    services.Single().Tray.Rectangle = null;
    var unavailable = await backend.Invoke("main", "desktop.tray.rectangle", Resource(tray.GetProperty("value").GetProperty("token").GetString()!));
    Check(unavailable.GetProperty("value").ValueKind == JsonValueKind.Null, "Unavailable tray rectangle must remain absent.");
});
Passed("application environment, browsing data capabilities and optional tray geometry");

Run(true, false, async (backend, services) =>
{
    var image = await backend.Invoke("main", "desktop.image.create", "{\"width\":1,\"height\":1,\"rgba\":\"AQIDBA==\"}");
    var imageToken = image.GetProperty("value").GetProperty("token").GetString()!;
    var borrowed = await backend.Invoke("other", "desktop.menu.create", "{\"items\":[{\"id\":\"bad\",\"text\":\"Borrowed\",\"imageToken\":\"" + imageToken + "\"}]}");
    Check(!borrowed.GetProperty("ok").GetBoolean() && services.Single().Disposed, "A menu accepted another document's image token.");
    var created = await backend.Invoke("main", "desktop.menu.create", "{\"items\":[{\"id\":\"own\",\"text\":\"Owned\",\"imageToken\":\"" + imageToken + "\"}]}");
    var menuToken = created.GetProperty("value").GetProperty("token").GetString()!;
    await backend.Invoke("main", "desktop.resource.close", Resource(imageToken));
    await backend.Invoke("main", "desktop.menu.attach", Resource(menuToken));
    await backend.OnUi(() => Check(services.Last().Driver.Attachments.Single().Menu.Items.Single().Options.Icon!.Pixels.Span[0] == 1,
        "Closing an image token invalidated an owned menu icon."));
});
Passed("menu icon token ownership and retained immutable image lifetime");

Run(true, false, async (backend, _) =>
{
    var main = backend.Hosts["main"];
    const string endpoint = "desktop.window.cursorConfinement";
    var denied = await backend.OpenEvents(main, "{}", waitReady: false, endpoint: endpoint);
    Check(!(await denied.Terminal.Task.WaitAsync(TimeSpan.FromSeconds(5))).GetProperty("ok").GetBoolean() && main.Confinement is null,
        "A window without the capability acquired a pointer constraint.");
    main.InteractionCapabilities |= WindowInteractionCapabilities.CursorConfinementRequest;
    var other = backend.Hosts["other"];
    other.InteractionCapabilities |= WindowInteractionCapabilities.CursorConfinementRequest;
    var forged = await backend.OpenEvents(main, "{\"windowId\":\"other\"}", waitReady: false, endpoint: endpoint);
    Check(!(await forged.Terminal.Task.WaitAsync(TimeSpan.FromSeconds(5))).GetProperty("ok").GetBoolean() && other.Confinement is null,
        "A confinement request escaped document scope.");
    var request = await backend.OpenEvents(main, "{}", credits: 4, waitReady: false, endpoint: endpoint);
    Check((await request.Read()).GetString() == "Pending", "Missing pending state.");
    var constraint = main.Confinement!;
    constraint.Activate();
    Check((await request.Read()).GetString() == "Active", "Missing active state.");
    constraint.Release();
    Check((await request.Read()).GetString() == "Released", "Missing released state.");
    Check((await request.Terminal.Task.WaitAsync(TimeSpan.FromSeconds(5))).GetProperty("ok").GetBoolean() && constraint.Disposed,
        "Completion retained the constraint.");
    var pending = await backend.OpenEvents(main, "{}", credits: 1, waitReady: false, endpoint: endpoint);
    await pending.Read();
    await backend.CancelEvents(pending);
    await main.Confinement!.Completion.WaitAsync(TimeSpan.FromSeconds(30));
    Check(main.Confinement.Disposed, "The constraint was not disposed.");
    var revoked = await backend.OpenEvents(main, "{}", waitReady: false, endpoint: endpoint);
    await revoked.Read();
    main.Confinement!.Activate();
    await revoked.Read();
    await backend.Activate("main");
    await main.Confinement!.Completion.WaitAsync(TimeSpan.FromSeconds(30));
    Check(main.Confinement.Disposed, "The constraint was not disposed.");
});
Run(false, false, async (backend, _) =>
{
    var main = backend.Hosts["main"];
    main.InteractionCapabilities |= WindowInteractionCapabilities.CursorConfinementRequest;
    var denied = await backend.OpenEvents(main, "{}", waitReady: false, endpoint: "desktop.window.cursorConfinement");
    Check(!(await denied.Terminal.Task.WaitAsync(TimeSpan.FromSeconds(5))).GetProperty("ok").GetBoolean() && main.Confinement is null,
        "A document without permission acquired a pointer constraint.");
});
Passed("window confinement permissions, activation, release and revocation");

Run(true, false, async (backend, _) =>
{
    var capabilities = await backend.Invoke("main", "desktop.window.interactionCapabilities", "{}");
    Check((capabilities.GetProperty("value").GetInt32() & (int)WindowInteractionCapabilities.CursorIcon) != 0, "Interaction capabilities did not reflect the host.");
    await backend.Invoke("main", "desktop.window.cursor", "{\"icon\":\"Pointer\"}");
    Check(backend.Hosts["main"].Cursor == CursorIcon.Pointer, "Cursor mutation did not reach its owned host.");
    var unknown = await backend.Invoke("main", "desktop.window.cursor", "{\"icon\":999}");
    Check(!unknown.GetProperty("ok").GetBoolean() && backend.Hosts["main"].Cursor == CursorIcon.Pointer, "An unknown cursor value mutated the host.");
    var forged = await backend.Invoke("main", "desktop.window.cursor", "{\"icon\":\"Text\",\"windowId\":\"other\"}");
    Check(!forged.GetProperty("ok").GetBoolean() && backend.Hosts["other"].Cursor == CursorIcon.Default, "Advanced cursor scope escaped its owner window.");
    var deniedOwner = await backend.Invoke("main", "desktop.window.owner", "{\"ownerWindowId\":\"other\"}");
    Check(!deniedOwner.GetProperty("ok").GetBoolean() && backend.Hosts["main"].NativeOwner is null, "An ungranted window became a native owner.");
    var forgedHandle = await backend.Invoke("main", "desktop.window.owner", "{\"handle\":1}");
    Check(forgedHandle.GetProperty("error").GetProperty("code").GetString() == "invalid_arguments", "A guest supplied an undeclared native handle.");
    await backend.Invoke("main", "desktop.window.progress", "{\"progress\":{\"state\":\"Normal\",\"value\":0.5}}");
    Check(backend.Hosts["main"].Progress?.Value == 0.5, "Taskbar progress lost its value.");
    var invalid = await backend.Invoke("main", "desktop.window.progress", "{\"progress\":{\"state\":\"Normal\",\"value\":2}}");
    Check(!invalid.GetProperty("ok").GetBoolean() && backend.Hosts["main"].Progress?.Value == 0.5, "Invalid progress changed native state.");
    backend.Hosts["main"].InteractionCapabilities = WindowInteractionCapabilities.None;
    var unavailable = await backend.Invoke("main", "desktop.window.cursor", "{\"icon\":\"Wait\"}");
    Check(!unavailable.GetProperty("ok").GetBoolean() && backend.Hosts["main"].Cursor == CursorIcon.Pointer, "Unsupported interaction succeeded.");
});
Passed("optional window interactions validate capabilities, arguments and owner scope");

Run(true, true, async (backend, _) =>
{
    var accepted = await backend.Invoke("main", "desktop.window.owner", "{\"ownerWindowId\":\"other\"}");
    Check(accepted.GetProperty("ok").GetBoolean() && ReferenceEquals(backend.Hosts["main"].NativeOwner, backend.Hosts["other"]), "An allowed owner relationship was not applied.");
    var reverse = await backend.Invoke("other", "desktop.window.owner", "{\"ownerWindowId\":\"main\"}");
    Check(!reverse.GetProperty("ok").GetBoolean(), "Native owner scope became symmetric.");
    await backend.Invoke("main", "desktop.window.owner", "{\"ownerWindowId\":null}");
    Check(backend.Hosts["main"].NativeOwner is null, "Clearing the native owner failed.");
});
Passed("native owner relationships require directional configured window access");

Run(true, false, async (backend, _) =>
{
    await backend.Session.GetWindow("main").CreateWebViewAsync("presentation", new(), new(0, 0, 32, 32));
    var child = backend.LastChild!;
    await backend.ActivateView(child);
    var capabilities = await backend.InvokeView(child, "desktop.webview.presentationCapabilities", "{}");
    Check(capabilities.GetProperty("value").GetProperty("appearance").GetInt32() == 3
        && capabilities.GetProperty("value").GetProperty("printing").GetInt32() == 1, "WebView presentation capabilities were inaccurate.");
    await backend.InvokeView(child, "desktop.webview.background", "{\"color\":{\"red\":1,\"green\":2,\"blue\":3}}");
    Check(child.Background == new RgbaColor(1, 2, 3, 255) && backend.Hosts["main"].Background is null, "Child background targeted its parent or lost the default alpha.");
    await backend.InvokeView(child, "desktop.webview.userAgent", "{\"userAgent\":\"Owned guest\"}");
    var invalid = await backend.InvokeView(child, "desktop.webview.userAgent", "{\"userAgent\":\"Invalid\\r\\nAgent\"}");
    Check(!invalid.GetProperty("ok").GetBoolean() && child.UserAgent == "Owned guest", "Invalid user-agent text reached the host.");
    var unsupported = await backend.InvokeView(child, "desktop.webview.print", "{\"dialog\":\"Browser\"}");
    Check(!unsupported.GetProperty("ok").GetBoolean() && child.PrintRequests == 0, "Unsupported print dialog succeeded.");
    var submitted = await backend.InvokeView(child, "desktop.webview.print", "{}");
    Check(submitted.GetProperty("ok").GetBoolean() && child.PrintRequests == 1 && backend.Hosts["main"].PrintRequests == 0,
        "Print-dialog request did not reach the authenticated child.");
});
Passed("child appearance and print-dialog operations preserve supported capabilities and ownership");
Run(true, false, async (backend, services) =>
{
    var cleared = await backend.Invoke("main", "desktop.clipboard.clear", "{}");
    Check(cleared.GetProperty("ok").GetBoolean() && services.Single().ClipboardCleared && !services.Single().Disposed,
        "Clipboard clearing did not invoke its application-owned writer service.");
    var unknown = await backend.Invoke("main", "desktop.clipboard.clear", "{\"all\":true}");
    Check(unknown.GetProperty("error").GetProperty("code").GetString() == "invalid_arguments" && services.Count == 1,
        "Undeclared clipboard arguments created a native service.");
});
Passed("explicit clipboard clearing uses an owned fake service and strict empty arguments");
Run(true, false, async (backend, services) =>
{
    var known = await backend.Invoke("main", "desktop.path.knownDirectory", "{\"directory\":\"Downloads\"}");
    Check(known.GetProperty("value").GetProperty("path").GetString() == "synthetic/Downloads" && services.Single().Disposed,
        "Known-directory query did not use and release its fake service.");
    var invalid = await backend.Invoke("main", "desktop.path.knownDirectory", "{\"directory\":999}");
    Check(!invalid.GetProperty("ok").GetBoolean() && services.Count == 1, "Unknown directory enum reached a native service.");
    var forged = await backend.Invoke("main", "desktop.path.knownDirectory", "{\"directory\":\"Data\",\"applicationId\":\"guest\"}");
    Check(forged.GetProperty("error").GetProperty("code").GetString() == "invalid_arguments" && services.Count == 1,
        "Guest-supplied application identity reached a native known-directory query.");
});
Passed("known-directory queries validate enum values and preserve trusted application identity");
Run(true, false, async (backend, _) =>
{
    var current = await backend.Invoke("main", "desktop.app.currentMonitor", "{}");
    Check(current.GetProperty("value").GetProperty("id").GetString() == "primary"
        && ReferenceEquals(backend.LastMonitorWindow, backend.Hosts["main"]), "Current-monitor query did not use the authenticated native window.");
    var denied = await backend.Invoke("main", "desktop.app.currentMonitor", "{\"windowId\":\"other\"}");
    Check(!denied.GetProperty("ok").GetBoolean() && ReferenceEquals(backend.LastMonitorWindow, backend.Hosts["main"]),
        "Current-monitor query escaped its window access scope.");
    var inside = await backend.Invoke("main", "desktop.app.monitorFromPoint", "{\"point\":{\"x\":20,\"y\":30}}");
    Check(inside.GetProperty("value").GetProperty("scaleFactor").GetDouble() == 1.5, "Point-monitor query lost monitor DPI.");
    var outside = await backend.Invoke("main", "desktop.app.monitorFromPoint", "{\"point\":{\"x\":-1,\"y\":30}}");
    Check(outside.GetProperty("value").ValueKind == JsonValueKind.Null, "An out-of-display point must remain absent.");
    backend.EnvironmentCapabilities &= ~DesktopCapabilities.CurrentMonitor;
    var unsupported = await backend.Invoke("main", "desktop.app.currentMonitor", "{}");
    Check(!unsupported.GetProperty("ok").GetBoolean(), "Current-monitor query ignored an unavailable backend capability.");
});
Passed("current-window and point monitor queries enforce scoped capability-aware access");
Run(true, false, async (backend, services) =>
{
    var message = await backend.Invoke("main", "desktop.dialog.message", """
        {"options":{"title":"Confirm","message":"Choose","buttons":"YesNoCancel","yesLabel":"Proceed","noLabel":"Skip","cancelLabel":"Back"}}
        """);
    Check(message.GetProperty("value").GetString() == "Yes" && services.Single().LastMessageOptions is { YesLabel: "Proceed", NoLabel: "Skip", CancelLabel: "Back" }
        && ReferenceEquals(services.Single().LastParent, backend.Hosts["main"]) && services.Single().Disposed,
        "Custom message labels, native parent or dialog lifetime were not preserved.");
    await backend.Invoke("main", "desktop.dialog.message", "{\"options\":{\"title\":\"Confirm\",\"message\":\"Apply\",\"buttons\":\"OkCancel\",\"okLabel\":\"Apply\",\"cancelLabel\":\"Return\"}}");
    Check(services.Last().LastMessageOptions is { OkLabel: "Apply", CancelLabel: "Return" }, "Custom OK/Cancel labels were dropped.");
    var denied = await backend.Invoke("main", "desktop.dialog.message", "{\"windowId\":\"other\",\"options\":{\"title\":\"Denied\",\"message\":\"Denied\"}}");
    Check(!denied.GetProperty("ok").GetBoolean() && services.Count == 2, "A dialog escaped its parent window scope.");
    var folders = await backend.Invoke("main", "desktop.dialog.file", "{\"options\":{\"kind\":\"OpenFolders\",\"title\":\"Folders\"}}");
    Check(folders.GetProperty("value").GetProperty("paths").GetArrayLength() == 2 && services.Last().LastFileOptions?.Kind == FileDialogKind.OpenFolders
        && services.Last().Disposed, "Multiple-folder selection lost its kind, results or owned lifetime.");
    foreach (var directory in new[] { "Public", "Templates", "AppLog" })
    {
        var known = await backend.Invoke("main", "desktop.path.knownDirectory", "{\"directory\":\"" + directory + "\"}");
        Check(known.GetProperty("value").GetProperty("path").GetString() == "synthetic/" + directory
            && services.Last().LastApplicationId == "synthetic.app", "Extended known folders lost their trusted application identity.");
    }
});
Passed("custom dialog labels, multiple-folder results and extended known folders preserve authority");

Run(true, false, async (backend, _) =>
{
    await backend.Session.GetWindow("main").CreateWebViewAsync("events-child", new(), new(0, 0, 32, 32));
    var child = backend.LastChild!; await backend.ActivateView(child);
    var window = await backend.OpenEvents(backend.Hosts["main"], "{\"name\":\"route\"}");
    var childWindow = await backend.OpenEvents(child, "{\"name\":\"route\",\"scope\":\"Window\"}");
    var primaryView = await backend.OpenEvents(backend.Hosts["main"], "{\"name\":\"route\",\"scope\":\"WebView\"}");
    var childView = await backend.OpenEvents(child, "{\"name\":\"route\",\"scope\":\"WebView\"}");
    Check(Delivered(await backend.Invoke("main", "desktop.events.emit", EventArgs("route"))) == 2,
        "Window events did not reach exactly the window-scoped listeners.");
    Check((await window.Read()).GetProperty("target").GetProperty("windowId").GetString() == "main", "Resolved window routing metadata was lost.");
    await childWindow.Read();
    Check(primaryView.IsEmpty && childView.IsEmpty, "Window emission spilled into WebView listeners.");
    Check(Delivered(await backend.Invoke("main", "desktop.events.emit", EventArgs("route", "{\"kind\":\"WebView\",\"webViewId\":\"events-child\"}"))) == 1,
        "Explicit child WebView emission was not isolated.");
    Check((await childView.Read()).GetProperty("target").GetProperty("webViewId").GetString() == "events-child", "Resolved WebView target metadata was lost.");
    Check(Delivered(await backend.InvokeView(child, "desktop.events.emit", EventArgs("route", "{\"kind\":\"WebView\"}"))) == 1,
        "Default child WebView target did not use authenticated context.");
    await backend.Acknowledge(childView, 0); await childView.Read();
    Check(Delivered(await backend.Invoke("main", "desktop.events.emit", EventArgs("route", "{\"kind\":\"WebView\"}"))) == 1,
        "Default primary WebView emission did not stay on the primary view.");
    await primaryView.Read();
    var forged = await backend.Invoke("main", "desktop.events.emit", EventArgs("route", "{\"kind\":\"Window\",\"windowId\":\"other\"}"));
    Check(!forged.GetProperty("ok").GetBoolean(), "An event bypassed the cross-window allowlist.");
    var mixed = await backend.Invoke("main", "desktop.events.emit", EventArgs("route", "{\"kind\":\"Window\",\"webViewId\":\"events-child\"}"));
    Check(!mixed.GetProperty("ok").GetBoolean(), "An inconsistent event target union was accepted.");
    var invalid = await backend.OpenEvents(child, "{\"name\":\"route\",\"scope\":999}", waitReady: false);
    Check(!(await invalid.Terminal.Task.WaitAsync(TimeSpan.FromSeconds(5))).GetProperty("ok").GetBoolean() && !invalid.Ready.Task.IsCompleted,
        "Invalid subscription scope reported readiness.");
});
Passed("event readiness, Window/WebView routing and target-union authorization");

Run(true, false, async (backend, _) =>
{
    var app = await backend.OpenEvents(backend.Hosts["main"], "{\"name\":\"app\",\"scope\":\"App\"}");
    var denied = await backend.Invoke("main", "desktop.events.emit", EventArgs("app", "{\"kind\":\"App\"}"));
    Check(!denied.GetProperty("ok").GetBoolean() && app.IsEmpty, "Endpoint permission implicitly granted app event fanout.");
});
Passed("app event emission denies without trusted opt-in");

Run(true, false, async (backend, _) =>
{
    var own = await backend.OpenEvents(backend.Hosts["main"], "{\"name\":\"app\",\"scope\":\"App\"}");
    var other = await backend.OpenEvents(backend.Hosts["other"], "{\"name\":\"app\",\"scope\":\"App\"}");
    var window = await backend.OpenEvents(backend.Hosts["main"], "{\"name\":\"app\"}");
    Check(Delivered(await backend.Invoke("main", "desktop.events.emit", EventArgs("app", "{\"kind\":\"App\"}"))) == 1,
        "App fanout exceeded the source's authorized window recipients.");
    Check((await own.Read()).GetProperty("target").GetProperty("kind").GetString() == "App" && other.IsEmpty && window.IsEmpty,
        "App fanout crossed recipient or scope boundaries.");
    var reverse = await backend.Invoke("other", "desktop.events.emit", EventArgs("app", "{\"kind\":\"App\"}"));
    Check(!reverse.GetProperty("ok").GetBoolean(), "App source opt-in became symmetric.");
}, appEvents: true);
Passed("app fanout reports only authorized live subscriptions");

Run(true, true, async (backend, _) =>
{
    var own = await backend.OpenEvents(backend.Hosts["main"], "{\"name\":\"app\",\"scope\":\"App\"}");
    var other = await backend.OpenEvents(backend.Hosts["other"], "{\"name\":\"app\",\"scope\":\"App\"}");
    Check(Delivered(await backend.Invoke("main", "desktop.events.emit", EventArgs("app", "{\"kind\":\"App\"}"))) == 2,
        "App fanout ignored an explicit cross-window recipient grant.");
    await own.Read(); await other.Read();
    var view = await backend.OpenEvents(backend.Hosts["other"], "{\"name\":\"view\",\"scope\":\"WebView\"}");
    var target = "{\"kind\":\"WebView\",\"webViewId\":\"" + backend.Session.GetWindow("other").WebViewId + "\"}";
    Check(Delivered(await backend.Invoke("main", "desktop.events.emit", EventArgs("view", target))) == 1, "Explicit cross-window WebView grant was ignored.");
    await view.Read();
    await backend.Session.GetWindow("other").CloseAsync();
    Check(Delivered(await backend.Invoke("main", "desktop.events.emit", EventArgs("app", "{\"kind\":\"App\"}"))) == 1,
        "App fanout retained a closed document subscription.");
}, appEvents: true);
Passed("explicit app and WebView recipients retain close cleanup boundaries");

Run(true, false, async (backend, _) =>
{
    var once = await backend.OpenEvents(backend.Hosts["main"], "{\"name\":\"once\",\"once\":true}", credits: 1);
    Check(Delivered(await backend.Invoke("main", "desktop.events.emit", EventArgs("once"))) == 1, "Once did not enqueue its first event.");
    for (var index = 0; index < 40; index++)
        Check(Delivered(await backend.Invoke("main", "desktop.events.emit", EventArgs("once"))) == 0, "Once was not retired before later emissions.");
    Check(once.IsEmpty, "An event bypassed exhausted consumer credit.");
    await backend.Acknowledge(once, 0); await once.Read(); await backend.Acknowledge(once, 1);
    Check((await once.Terminal.Task.WaitAsync(TimeSpan.FromSeconds(5))).GetProperty("ok").GetBoolean(), "Once did not complete after exactly one event.");
    var bounded = await backend.OpenEvents(backend.Hosts["main"], "{\"name\":\"bounded\"}", credits: 1);
    for (var index = 0; index < 32; index++)
        Check(Delivered(await backend.Invoke("main", "desktop.events.emit", EventArgs("bounded"))) == 1, "A bounded event queue rejected an in-bound item.");
    Check(Delivered(await backend.Invoke("main", "desktop.events.emit", EventArgs("bounded"))) == 0
        && Delivered(await backend.Invoke("main", "desktop.events.emit", EventArgs("bounded"))) == 0,
        "An overflowing listener remained registered or accumulated unbounded items.");
    await backend.CancelEvents(bounded); await bounded.Terminal.Task.WaitAsync(TimeSpan.FromSeconds(5));
    var oversized = await backend.Invoke("main", "desktop.events.emit", "{\"name\":\"bounded\",\"payload\":\"" + new string('x', 16 * 1024) + "\"}");
    Check(!oversized.GetProperty("ok").GetBoolean(), "The 16 KiB serialized event payload limit was bypassed.");
});
Passed("once retires without credit and overflowing event queues remain bounded");

Run(true, true, async (backend, _) =>
{
    var child = await backend.Session.GetWindow("other").CreateWebViewAsync("moving-events", new(), new(0, 0, 32, 32));
    var host = backend.LastChild!; await backend.ActivateView(host);
    var old = await backend.OpenEvents(host, "{\"name\":\"moving\",\"scope\":\"WebView\"}");
    const string target = "{\"kind\":\"WebView\",\"webViewId\":\"moving-events\"}";
    Check(Delivered(await backend.Invoke("other", "desktop.events.emit", EventArgs("moving", target))) == 1, "Initial child parent authorization failed.");
    await old.Read();
    await child.ReparentAsync(backend.Session.GetWindow("main"), new(0, 0, 32, 32));
    await backend.ActivateView(host);
    var current = await backend.OpenEvents(host, "{\"name\":\"moving\",\"scope\":\"WebView\"}");
    var denied = await backend.Invoke("other", "desktop.events.emit", EventArgs("moving", target));
    Check(!denied.GetProperty("ok").GetBoolean(), "An emitter reused cached authorization after target reparenting.");
    Check(Delivered(await backend.Invoke("main", "desktop.events.emit", EventArgs("moving", target))) == 1, "Reactivated child did not acquire its current parent scope.");
    await current.Read();
    Check(old.IsEmpty, "A reparented document inherited an old event queue.");
});
Passed("event WebView targets re-resolve parent and document epoch after reparenting");

Run(true, false, async (backend, _) =>
{
    var host = backend.Hosts["main"];
    var context = new EndpointContext("main", new Uri("https://netwiv.localhost/index.html"), host.Activation.Epoch);
    const string request = "{\"name\":\"limit\"}";
    var active = new List<TestEventStream>();
    for (var index = 0; index < 31; index++)
        active.Add(await backend.OpenEvents(host, request, credits: 1));

    // Hold the last subscription directly so a wire permit remains for the rejection.
    await using (var last = backend.Bindings.Listen(new("limit"), context, default).GetAsyncEnumerator())
    {
        Check(await last.MoveNextAsync() && last.Current.Kind == EventFrameKind.Ready, "Missing final subscription.");
        var excess = await backend.OpenEvents(host, request, credits: 1, waitReady: false);
        var denied = await excess.Terminal.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Check(!excess.Ready.Task.IsCompleted && !denied.GetProperty("ok").GetBoolean()
            && denied.GetProperty("error").GetProperty("code").GetString() == "endpoint_failed",
            "The 33rd subscription must fail before readiness.");
    }

    // Fill all 32 wire permits. A one-shot publication retires the subscription
    // synchronously, but its unacknowledged Ready still owns the last permit.
    var once = await backend.OpenEvents(host, "{\"name\":\"limit\",\"once\":true}", credits: 1);
    Check(Delivered(await backend.Invoke("main", "desktop.events.emit", EventArgs("limit"))) == 32, "Expected exactly 32 deliveries.");
    var waiting = await backend.OpenEvents(host, request, credits: 1, waitReady: false);
    Check(!waiting.Ready.Task.IsCompleted && !waiting.Terminal.Task.IsCompleted, "An event stream bypassed document credit.");
    await backend.CancelEvents(once);
    await once.Terminal.Task.WaitAsync(TimeSpan.FromSeconds(30));
    await waiting.Ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
    active.Add(waiting);
    foreach (var stream in active)
    {
        await backend.Acknowledge(stream, 0);
        await backend.CancelEvents(stream);
        await stream.Terminal.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }
    var before = await backend.OpenEvents(backend.Hosts["main"], "{\"name\":\"navigation\"}", credits: 1);
    await backend.Activate("main");
    var after = await backend.OpenEvents(backend.Hosts["main"], "{\"name\":\"navigation\"}", credits: 1);
    Check(Delivered(await backend.Invoke("main", "desktop.events.emit", EventArgs("navigation"))) == 1 && before.IsEmpty,
        "Navigation retained an old event subscription or inherited readiness.");
    await backend.CancelEvents(after); await after.Terminal.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Check(Delivered(await backend.Invoke("main", "desktop.events.emit", EventArgs("navigation"))) == 0, "Explicit cancellation retained a subscription.");
    var abandoned = await backend.OpenEventsThenNavigate(backend.Hosts["main"], "{\"name\":\"pending\"}");
    var current = await backend.OpenEvents(backend.Hosts["main"], "{\"name\":\"pending\"}");
    Check(Delivered(await backend.Invoke("main", "desktop.events.emit", EventArgs("pending"))) == 1
        && !abandoned.Ready.Task.IsCompleted && abandoned.IsEmpty,
        "Navigation before subscription admission sent readiness or events to the retired document.");
    await backend.CancelEvents(current);
});
Passed("subscription admission, unsubscribe and navigation cleanup preserve document ownership");

Run(false, true, async (backend, _) =>
{
    Check(!(await backend.Invoke("main", "desktop.window.create", "{\"windowId\":\"created\"}")).GetProperty("ok").GetBoolean(), "Creation bypassed its endpoint grant.");
    Check(backend.Session.Windows.Count == 2, "Denied window creation reached the backend.");
});
Run(true, false, async (backend, _) =>
{
    Check(!(await backend.Invoke("main", "desktop.window.create", "{\"windowId\":\"created\"}")).GetProperty("ok").GetBoolean(), "Creation bypassed the window allowlist.");
    Check(!(await backend.Invoke("main", "desktop.webview.create", "{\"webViewId\":\"foreign\",\"windowId\":\"other\",\"bounds\":{\"x\":0,\"y\":0,\"width\":20,\"height\":20}}")).GetProperty("ok").GetBoolean(), "Child creation bypassed parent authority.");
});
Run(true, true, async (backend, _) =>
{
    var created = await backend.Invoke("main", "desktop.window.create", "{\"windowId\":\"created\",\"title\":\"Created\",\"width\":300,\"height\":200,\"url\":\"https://example.invalid/\"}");
    Check(created.GetProperty("ok").GetBoolean() && created.GetProperty("value").GetProperty("webViewId").GetString() == "created:main", "Allowed creation did not return the native-owned identity.");
    Check(backend.LastWindowOptions?.Title == "Created" && backend.LastWindowWebOptions?.Source?.Host == "example.invalid", "Creation changed the supplied safe options.");
    Check(!(await backend.Invoke("main", "desktop.window.create", "{\"windowId\":\"created\"}")).GetProperty("ok").GetBoolean(), "Duplicate window creation succeeded.");
    Check(!(await backend.Invoke("main", "desktop.window.create", "{\"windowId\":\"unlisted\"}")).GetProperty("ok").GetBoolean(), "Creation implicitly expanded the target allowlist.");
    await backend.Activate("main");
    Check(!backend.Session.GetWindow("created").IsClosed, "Creator navigation closed an application-owned window.");
    await backend.Activate("created");
    Check(!(await backend.Invoke("created", "desktop.window.title", "{\"windowId\":\"main\",\"title\":\"Denied\"}")).GetProperty("ok").GetBoolean(), "New windows inherited reverse access grants.");
});
Passed("guest window creation requires grants and finite target authority with application lifetime");

Run(true, false, async (backend, _) =>
{
    Check((await backend.Invoke("main", "desktop.webview.create", ChildArgs("selected"))).GetProperty("ok").GetBoolean(), "Own child creation failed.");
    var child = backend.LastChild!;
    await backend.ActivateView(child);
    var bounds = "{\"webViewId\":\"selected\",\"bounds\":{\"x\":2,\"y\":3,\"width\":40,\"height\":50}}";
    Check((await backend.Invoke("main", "desktop.webview.bounds", bounds)).GetProperty("ok").GetBoolean() && child.Bounds == new LogicalRect(2, 3, 40, 50), "Explicit child bounds selected the primary view.");
    await backend.Invoke("main", "desktop.webview.visible", "{\"webViewId\":\"selected\",\"value\":false}");
    Check(!child.Visible, "Child visibility did not target the child.");
    Check(!(await backend.Invoke("main", "desktop.webview.navigate", "{\"webViewId\":\"selected\",\"windowId\":\"main\",\"url\":\"https://example.invalid/\"}")).GetProperty("ok").GetBoolean(), "Mixed window and view target was admitted.");
    Check(!(await backend.Invoke("main", "desktop.webview.create", "{\"webViewId\":\"unsafe\",\"profileDirectory\":\"synthetic\",\"bounds\":{\"x\":0,\"y\":0,\"width\":20,\"height\":20}}")).GetProperty("ok").GetBoolean(), "Guest profile settings were accepted.");
    Check(!(await backend.Invoke("main", "desktop.webview.create", ChildArgs("unsafe", "file:///synthetic.html"))).GetProperty("ok").GetBoolean(), "Unsafe creation source was accepted.");
    await backend.Activate("main");
    Check(!backend.Session.GetWebView("selected").IsClosed, "Creator navigation closed a parent-owned child.");
    var list = await backend.Invoke("main", "desktop.webview.list", "{}");
    Check(list.GetProperty("value").GetArrayLength() == 2, "Parent view discovery omitted the child.");
    await backend.Session.GetWindow("main").CloseAsync();
    Check(child.Closed, "Parent close did not close its native child.");
});
Passed("child selection, strict creation DTOs and parent lifetime preserve authority");

Run(true, false, async (backend, _) =>
{
    await backend.Invoke("main", "desktop.webview.create", ChildArgs("moving-control"));
    var view = backend.Session.GetWebView("moving-control");
    await backend.ActivateView(backend.LastChild!);
    Check(!(await backend.Invoke("main", "desktop.webview.reparent", MoveArgs("moving-control", "other"))).GetProperty("ok").GetBoolean(), "Reparent ignored destination access.");
    await view.ReparentAsync(backend.Session.GetWindow("other"), new(0, 0, 20, 20));
    Check(!(await backend.Invoke("main", "desktop.webview.visible", "{\"webViewId\":\"moving-control\",\"value\":true}")).GetProperty("ok").GetBoolean(), "Selected view retained authority over its old parent.");
    Check(!(await backend.Invoke("main", "desktop.webview.reparent", MoveArgs("moving-control", "main"))).GetProperty("ok").GetBoolean(), "Reparent ignored current source access.");
});
Run(true, true, async (backend, _) =>
{
    await backend.Invoke("main", "desktop.webview.create", ChildArgs("movable"));
    Check((await backend.Invoke("main", "desktop.webview.reparent", MoveArgs("movable", "other"))).GetProperty("ok").GetBoolean(), "Authorized child reparent failed.");
    Check(backend.Session.GetWebView("movable").Parent.Id == "other", "Reparent did not update the selected view's owner.");
    Check((await backend.Invoke("main", "desktop.webview.close", "{\"webViewId\":\"movable\"}")).GetProperty("ok").GetBoolean(), "Authorized child close failed.");
    Check(!(await backend.Invoke("main", "desktop.webview.close", "{}")).GetProperty("ok").GetBoolean(), "Child close destroyed a primary view.");
});
Passed("child reparent and close resolve current source and destination authority");

Run(true, false, async (backend, _) =>
{
    var parent = backend.Hosts["main"];
    parent.FailNextChild = true;
    Check(!(await backend.Invoke("main", "desktop.webview.create", ChildArgs("retry"))).GetProperty("ok").GetBoolean(), "Synthetic native failure unexpectedly succeeded.");
    Check((await backend.Invoke("main", "desktop.webview.create", ChildArgs("retry"))).GetProperty("ok").GetBoolean(), "Failed creation leaked its ID or reservation.");
    Check(!(await backend.Invoke("main", "desktop.webview.create", ChildArgs("retry"))).GetProperty("ok").GetBoolean(), "Duplicate child creation succeeded.");
    for (var index = 0; index < 30; index++)
        Check((await backend.Invoke("main", "desktop.webview.create", ChildArgs("limit-" + index))).GetProperty("ok").GetBoolean(), "An in-bound child was rejected.");
    parent.ChildCreationGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    var pending = backend.Invoke("main", "desktop.webview.create", ChildArgs("pending-child"));
    await parent.ChildCreationStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
    Check(backend.Session.GetWindow("main").WebViews.Count == 33, "Pending child was not reserved.");
    Check(!(await backend.Invoke("main", "desktop.webview.create", ChildArgs("excess"))).GetProperty("ok").GetBoolean(), "Pending creation bypassed the parent limit.");
    parent.ChildCreationGate.SetResult();
    Check((await pending).GetProperty("ok").GetBoolean(), "Admitted pending creation failed.");
    parent.ChildCreationGate = null;
    await backend.Session.GetWebView("retry").CloseAsync();
    Check((await backend.Invoke("main", "desktop.webview.create", ChildArgs("excess"))).GetProperty("ok").GetBoolean(), "Closing a child did not release capacity.");
});
Passed("child creation bounds include in-flight work and release failed reservations");
Run(true, true, async (backend, _) =>
{
    await backend.SendThenNavigate("main", "desktop.window.create", "{\"windowId\":\"created\"}");
    await backend.SendThenNavigate("main", "desktop.webview.create", ChildArgs("stale-child"));
    var views = await backend.Invoke("main", "desktop.webview.list", "{}");
    Check(backend.Session.Windows.Count == 2 && views.GetProperty("value").GetArrayLength() == 1,
        "Retired creation requests reached native admission.");
    Check((await backend.Invoke("main", "desktop.webview.create", ChildArgs("stale-child"))).GetProperty("ok").GetBoolean(),
        "Rejected creation retained its reservation.");
});
Passed("navigation before native admission rejects creation without leaked IDs");

Run(true, false, async (backend, _) =>
{
    await backend.Invoke("main", "desktop.webview.create", ChildArgs("queued-selection"));
    var child = backend.LastChild!;
    await backend.ActivateView(child);
    child.MutationGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    var pending = backend.Invoke("main", "desktop.webview.bounds", "{\"webViewId\":\"queued-selection\",\"bounds\":{\"x\":1,\"y\":2,\"width\":30,\"height\":40}}");
    await child.MutationQueued.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await backend.Session.GetWebView("queued-selection").ReparentAsync(backend.Session.GetWindow("other"), new(0, 0, 20, 20));
    child.MutationGate.SetResult();
    Check(!(await pending).GetProperty("ok").GetBoolean() && child.Bounds == default,
        "A backend's second queue modified a view after its parent changed.");
});
Run(true, false, async (backend, _) =>
{
    await backend.Invoke("main", "desktop.webview.create", ChildArgs("queued-epoch"));
    var child = backend.LastChild!;
    await backend.ActivateView(child);
    child.MutationGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    var pending = backend.Invoke("main", "desktop.webview.visible", "{\"webViewId\":\"queued-epoch\",\"value\":false}");
    await child.MutationQueued.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await backend.ActivateView(child);
    child.MutationGate.SetResult();
    Check((await pending).GetProperty("ok").GetBoolean() && !child.Visible,
        "Target-page navigation incorrectly revoked another caller's native-object control.");
});
Passed("selected mutation guards survive nested native queues and distinguish page from object ownership");
Run(true, true, async (backend, _) =>
{
    backend.Hosts["main"].CommitChildDocuments = false;
    Check((await backend.Invoke("main", "desktop.webview.create", ChildArgs("initializing"))).GetProperty("ok").GetBoolean(), "A not-yet-loaded child could not be created.");
    var child = backend.LastChild!;
    Check((await backend.Invoke("main", "desktop.webview.bounds", "{\"webViewId\":\"initializing\",\"bounds\":{\"x\":1,\"y\":2,\"width\":30,\"height\":40}}")).GetProperty("ok").GetBoolean()
        && child.Bounds.Width == 30, "Initial native layout incorrectly required a committed child document.");
    Check((await backend.Invoke("main", "desktop.webview.reparent", MoveArgs("initializing", "other"))).GetProperty("ok").GetBoolean(), "An initializing child could not be reparented.");
    Check((await backend.Invoke("main", "desktop.webview.close", "{\"webViewId\":\"initializing\"}")).GetProperty("ok").GetBoolean() && child.Closed,
        "An initializing child could not be closed.");
});
Passed("initial child layout and lifetime controls work before the first document commits");
Run(true, false, async (backend, _) =>
{
    await backend.Invoke("main", "desktop.webview.create", ChildArgs("transitioning"));
    var child = backend.LastChild!;
    child.MutationGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    var pending = backend.Invoke("main", "desktop.webview.bounds", "{\"webViewId\":\"transitioning\",\"bounds\":{\"x\":1,\"y\":2,\"width\":30,\"height\":40}}");
    await child.MutationQueued.Task.WaitAsync(TimeSpan.FromSeconds(5));
    child.ReparentGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    var view = backend.Session.GetWebView("transitioning");
    var moving = view.ReparentAsync(backend.Session.GetWindow("other"), new(0, 0, 20, 20)).AsTask();
    await child.ReparentEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Check(view.Parent.Id == "main" && ReferenceEquals(child.Parent, backend.Hosts["other"]), "The fake did not hold the native/logical parent publication boundary.");
    child.MutationGate.SetResult();
    Check(!(await pending).GetProperty("ok").GetBoolean() && child.Bounds == default,
        "A queued mutation ran during native reparent before logical parent publication.");
    var competing = await backend.Invoke("main", "desktop.webview.reparent", MoveArgs("transitioning", "main"));
    Check(!competing.GetProperty("ok").GetBoolean(), "A competing operation captured ownership during a reparent transition.");
    child.ReparentGate.SetResult(); await moving;
});
Passed("native reparent transitions reject queued mutations and competing ownership capture");
Run(true, false, async (backend, _) =>
{
    await backend.Invoke("main", "desktop.webview.create", ChildArgs("aba"));
    var child = backend.LastChild!;
    child.MutationGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    var pending = backend.Invoke("main", "desktop.webview.bounds", "{\"webViewId\":\"aba\",\"bounds\":{\"x\":1,\"y\":2,\"width\":30,\"height\":40}}");
    await child.MutationQueued.Task.WaitAsync(TimeSpan.FromSeconds(5));
    var view = backend.Session.GetWebView("aba");
    await view.ReparentAsync(backend.Session.GetWindow("other"), new(0, 0, 20, 20));
    await view.ReparentAsync(backend.Session.GetWindow("main"), new(0, 0, 20, 20));
    child.MutationGate.SetResult();
    Check(!(await pending).GetProperty("ok").GetBoolean() && child.Bounds == default && view.Parent.Id == "main",
        "Moving back to the original parent revived an old queued ownership admission.");
});
Passed("ownership generations reject parent ABA without relying on target document epochs");
Run(true, false, async (backend, services) =>
{
    Check((await backend.Invoke("main", "desktop.clipboard.readText", "{}")).GetProperty("value").GetString() == "synthetic-text", "Clipboard text did not flow through the owned service.");
    Check(services.Last().Disposed, "Clipboard reads retained their native service.");
    Check((await backend.Invoke("main", "desktop.clipboard.readHtml", "{}")).GetProperty("value").GetString() == "<b>synthetic</b>", "Clipboard HTML did not flow through the owned service.");
    await backend.Invoke("main", "desktop.clipboard.writeText", "{\"text\":\"written\"}");
    var writer = services.Last();
    Check(writer.WrittenText == "written" && !writer.Disposed, "Clipboard text write did not retain the writer service.");
    await backend.Invoke("main", "desktop.clipboard.writeHtml", "{\"text\":\"<b>written</b>\"}");
    Check(services.Last().WrittenHtml == "<b>written</b>", "Clipboard HTML write changed the fragment.");
    var image = await backend.Invoke("main", "desktop.clipboard.readImage", "{}");
    var token = image.GetProperty("value").GetProperty("token").GetString()!;
    Check((await backend.Binary("main", "desktop.image.pixels", Resource(token))).SequenceEqual(new byte[] { 1, 2, 3, 255 }), "Clipboard image pixels were not retained independently of the service.");
    Check(!(await backend.Invoke("other", "desktop.clipboard.writeImage", Resource(token))).GetProperty("ok").GetBoolean()
        && writer.WrittenImage is null, "A foreign document wrote an image using a copied token.");
    await backend.Invoke("main", "desktop.clipboard.writeImage", Resource(token));
    Check(writer.WrittenImage?.Width == 1 && !writer.Disposed, "Owned clipboard image write failed or disposed the committed writer.");
    var oversized = "{\"text\":\"" + new string('x', 512 * 1024 + 1) + "\"}";
    Check(!(await backend.Invoke("main", "desktop.clipboard.writeText", oversized)).GetProperty("ok").GetBoolean()
        && writer.WrittenText == "written" && !writer.Disposed, "Oversized clipboard data reached native write or disposed the committed writer.");
    await backend.Activate("main");
    Check(!(await backend.Invoke("main", "desktop.clipboard.writeImage", Resource(token))).GetProperty("ok").GetBoolean(), "Clipboard image authority survived document replacement.");
}, serviceFeatures: true);
Passed("typed clipboard routes retain image ownership, text bounds and committed writer lifetime using fakes");
Run(false, false, async (backend, services) =>
{
    Check(!(await backend.Invoke("main", "desktop.clipboard.readText", "{}")).GetProperty("ok").GetBoolean()
        && !(await backend.Invoke("main", "desktop.notifications.send", "{\"title\":\"Title\",\"body\":\"Body\"}")).GetProperty("ok").GetBoolean()
        && !(await backend.Invoke("main", "desktop.shortcuts.register", "{\"key\":\"A\",\"modifiers\":\"Control\"}")).GetProperty("ok").GetBoolean()
        && services.Count == 0, "Service routes granted themselves permission.");
}, serviceFeatures: true);
Run(true, false, async (backend, services) =>
{
    Check(!(await backend.Invoke("main", "desktop.clipboard.readText", "{}")).GetProperty("ok").GetBoolean() && services.Last().Disposed, "An unsupported clipboard operation succeeded or leaked.");
    Check(!(await backend.Invoke("main", "desktop.notifications.send", "{\"title\":\"Title\",\"body\":\"Body\"}")).GetProperty("ok").GetBoolean()
        && services.Last().LastNotification is null && services.Last().Disposed, "Unsupported notification submission reached native code.");
});
Run(true, false, async (backend, services) =>
{
    var receipt = await backend.Invoke("main", "desktop.notifications.send", "{\"title\":\"Title\",\"body\":\"Body\"}");
    Check(receipt.GetProperty("value").GetProperty("id").GetString() == "synthetic-notification"
        && services.Last().LastNotification?.ApplicationId == "synthetic.app" && !services.Last().Disposed, "Notification submission changed host identity or prematurely released its presentation owner.");
    Check(!(await backend.Invoke("main", "desktop.notifications.send", "{\"applicationId\":\"forged\",\"title\":\"Title\",\"body\":\"Body\"}")).GetProperty("ok").GetBoolean(), "A guest selected notification identity.");
}, serviceFeatures: true);
Passed("service capabilities and explicit grants gate notification receipts with host-selected identity");
Run(true, false, async (backend, services) =>
{
    Check(!(await backend.Invoke("main", "desktop.shortcuts.register", "{\"key\":\"A\",\"modifiers\":\"Control\",\"windowId\":\"other\"}")).GetProperty("ok").GetBoolean(), "A shortcut used an unauthorized native parent.");
    Check(!(await backend.Invoke("main", "desktop.shortcuts.register", "{\"key\":\"None\",\"modifiers\":\"Control\"}")).GetProperty("ok").GetBoolean(), "An invalid shortcut key was registered.");
    var registered = await backend.Invoke("main", "desktop.shortcuts.register", "{\"key\":\"A\",\"modifiers\":\"Control, Shift\"}");
    var token = registered.GetProperty("value").GetProperty("token").GetString()!;
    var owner = services.Last(); var shortcut = owner.RegisteredShortcut!;
    Check(!owner.Disposed && ReferenceEquals(owner.LastParent, backend.Hosts["main"]) && shortcut.Shortcut.Modifiers == (ShortcutModifiers.Control | ShortcutModifiers.Shift), "Registration did not preserve typed shortcut and parent ownership.");
    await backend.OpenStream("main", "desktop.shortcuts.events", Resource(token));
    await backend.AfterUiTurn(() => shortcut.HandlerCount == 2);
    await backend.OnUi(() => { shortcut.Press(); shortcut.Release(); });
    Check(!(await backend.Invoke("other", "desktop.resource.close", Resource(token))).GetProperty("ok").GetBoolean() && !shortcut.Disposed, "A copied shortcut token disposed another document's registration.");
    await backend.Invoke("main", "desktop.resource.close", Resource(token));
    Check(shortcut.HandlerCount == 0 && shortcut.Disposed && owner.Disposed, "Shortcut close retained handlers or native registration without consumer credit.");
    var second = await backend.Invoke("main", "desktop.shortcuts.register", "{\"key\":\"B\",\"modifiers\":\"Primary\"}");
    var next = services.Last();
    next.ShortcutReleaseSupported = false;
    await backend.OpenStream("main", "desktop.shortcuts.events", Resource(second.GetProperty("value").GetProperty("token").GetString()!));
    await backend.AfterUiTurn(() => next.RegisteredShortcut!.HandlerCount == 1);
    await backend.Activate("main");
    await next.DisposalFinished.WaitAsync(TimeSpan.FromSeconds(30));
    Check(next.Disposed && next.RegisteredShortcut!.HandlerCount == 0, "Navigation retained shortcut handlers.");
}, serviceFeatures: true);
Passed("owned shortcut registration, bounded event subscription and revocation cleanup use semantic keys");
Run(true, false, async (backend, services) =>
{
    backend.ShortcutRegistrationGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    await backend.FireInvoke("main", "desktop.shortcuts.register", "{\"key\":\"A\",\"modifiers\":\"Control\"}");
    await backend.AfterUiTurn(() => services.Count > 0 && services.Last().RegisteredShortcut is not null);
    var owner = services.Last();
    await backend.Activate("main");
    backend.ShortcutRegistrationGate.SetResult();
    await owner.DisposalFinished.WaitAsync(TimeSpan.FromSeconds(30));
    Check(owner.Disposed && owner.RegisteredShortcut!.Disposed, "Rejected registration retained a shortcut.");
}, serviceFeatures: true);
Run(true, false, async (backend, services) =>
{
    for (var index = 0; index < 128; index++)
        await backend.Invoke("main", "desktop.image.create", "{\"width\":1,\"height\":1,\"rgba\":\"AQID/w==\"}");
    Check(!(await backend.Invoke("main", "desktop.shortcuts.register", "{\"key\":\"A\",\"modifiers\":\"Control\"}")).GetProperty("ok").GetBoolean()
        && services.Last().Disposed && services.Last().RegisteredShortcut!.Disposed,
        "Quota rejection retained a native shortcut registration or service.");
}, serviceFeatures: true);
Passed("revoked asynchronous shortcut admission disposes native results before resource publication");
Run(true, false, async (backend, services) =>
{
    var image = await backend.Invoke("main", "desktop.image.create", "{\"width\":1,\"height\":1,\"rgba\":\"AQID/w==\"}");
    var imageToken = image.GetProperty("value").GetProperty("token").GetString()!;
    var created = await backend.Invoke("main", "desktop.tray.create", "{\"tooltip\":\"Tray\",\"menu\":[{\"id\":\"item\",\"text\":\"Item\",\"imageToken\":\"" + imageToken + "\"}]}");
    var token = created.GetProperty("value").GetProperty("token").GetString()!;
    var owner = services.Last();
    MenuRoot? root = null; long nodeId = 0;
    await backend.OnUi(() => { root = owner.Tray.Menu; nodeId = root!.Items.Single().Id; });
    await backend.Invoke("main", "desktop.resource.close", Resource(imageToken));
    await backend.OnUi(() => Check(root!.Items.Single().State.Icon!.Pixels.Span[0] == 1, "Closing the image token invalidated retained tray menu pixels."));
    for (var index = 0; index < 100; index++)
        Check((await backend.Invoke("main", "desktop.tray.menuUpdate", "{\"token\":\"" + token + "\",\"itemId\":\"item\",\"text\":\"Updated\",\"enabled\":true}")).GetProperty("ok").GetBoolean(), "Stable tray menu state updates hit a retired-graph limit.");
    await backend.OnUi(() => Check(ReferenceEquals(root, owner.Tray.Menu) && root!.Items.Single().Id == nodeId, "Tray state update replaced its native graph or IDs."));
    await backend.Invoke("main", "desktop.tray.update", "{\"token\":\"" + token + "\",\"tooltip\":\"New tooltip\"}");
    Check(ReferenceEquals(root, owner.Tray.Menu), "Tooltip update silently detached the declared tray menu.");
    await backend.Invoke("main", "desktop.tray.menuAttached", "{\"token\":\"" + token + "\",\"attached\":false}");
    Check(owner.Tray.Menu is null, "Tray menu detach did not clear the native attachment.");
    await backend.Invoke("main", "desktop.tray.menuAttached", "{\"token\":\"" + token + "\",\"attached\":true}");
    Check(ReferenceEquals(root, owner.Tray.Menu), "Tray menu reattachment created another graph.");
    Check(!(await backend.Invoke("main", "desktop.tray.menuUpdate", "{\"token\":\"" + token + "\",\"itemId\":\"item\",\"text\":\"Rejected\",\"children\":[]}")).GetProperty("ok").GetBoolean(), "Tray graph replacement was silently accepted.");
    Check(!(await backend.Invoke("other", "desktop.tray.menuAttached", "{\"token\":\"" + token + "\",\"attached\":false}")).GetProperty("ok").GetBoolean(), "A foreign document detached the tray menu.");
    await backend.Invoke("main", "desktop.resource.close", Resource(token));
    Check(owner.Disposed && owner.Tray.Disposed, "Closing a declarative tray leaked the service-owned graph.");
});
Passed("declarative tray menus reuse one owned graph across state updates, detach and reattach");
Run(true, false, async (backend, services) =>
{
    var created = await backend.Invoke("main", "desktop.tray.create", "{\"tooltip\":\"Tray\",\"menuPolicy\":\"PrimaryAndContext\",\"menu\":[{\"id\":\"chosen\",\"text\":\"Chosen\"}]}");
    var token = created.GetProperty("value").GetProperty("token").GetString()!;
    var owner = services.Last();
    var capabilities = await backend.Invoke("main", "desktop.tray.interactionCapabilities", Resource(token));
    Check(capabilities.GetProperty("value").GetProperty("eventCoordinates").GetBoolean(), "Optional native tray capabilities were lost.");
    await backend.Invoke("main", "desktop.tray.menuPolicy", "{\"token\":\"" + token + "\",\"policy\":\"None\"}");
    Check(owner.Tray.MenuPolicy == TrayMenuPolicy.None, "Tray menu policy did not reach the optional native interface.");
    await backend.OpenStream("main", "desktop.tray.pointerEvents", Resource(token));
    await backend.AfterUiTurn(() => owner.Tray.PointerHandlers == 1);
    await backend.OnUi(() => owner.Tray.TriggerPointer(new(TrayPointerEventKind.Click, new(5, 6), new(new(1, 2), new(16, 16)), TrayPointerButton.Left, TrayPointerButtonState.Released)));
    await backend.NextItem();
    var listeners = owner.Menus.ActivationSubscriberCount;
    await backend.OpenStream("main", "desktop.tray.menuEvents", Resource(token));
    await backend.AfterUiTurn(() => owner.Menus.ActivationSubscriberCount == listeners + 1);
    await backend.OnUi(() => Check(owner.Tray.Menu!.Items.Single().State.Enabled, "Omitted menu Enabled must default to true through generated JSON metadata."));
    await backend.OnUi(() => owner.Driver.Activate!(owner.Tray.Menu!.Items.Single().Id));
    Check((await backend.NextItem()).GetProperty("itemId").GetString() == "chosen", "Wrong tray menu activation.");
    await backend.Activate("main");
    await owner.DisposalFinished.WaitAsync(TimeSpan.FromSeconds(5));
    Check(owner.Disposed && owner.Tray.PointerHandlers == 0, "Navigation retained a tray pointer handler.");
}, serviceFeatures: true);
Run(true, false, async (backend, services) =>
{
    var created = await backend.Invoke("main", "desktop.tray.create", "{\"tooltip\":\"Tray\"}");
    var token = created.GetProperty("value").GetProperty("token").GetString()!;
    Check(!(await backend.Invoke("main", "desktop.tray.menuPolicy", "{\"token\":\"" + token + "\",\"policy\":\"None\"}")).GetProperty("ok").GetBoolean(), "Unsupported native tray policies returned success.");
    Check(!(await backend.Invoke("main", "desktop.tray.menuAttached", "{\"token\":\"" + token + "\",\"attached\":true}")).GetProperty("ok").GetBoolean(), "A tray accepted a menu that was never declared.");
    var resource = await backend.Invoke("main", "desktop.menu.create", "{\"items\":[{\"id\":\"menu\",\"text\":\"Menu\"}]}");
    var menuToken = resource.GetProperty("value").GetProperty("token").GetString()!;
    Check(!(await backend.Invoke("main", "desktop.menu.capabilities", Resource(menuToken))).GetProperty("value").GetProperty("popup").GetBoolean(), "Fake menu capabilities advertised unavailable native popup support.");
    Check(!(await backend.Invoke("main", "desktop.menu.popup", "{\"token\":\"" + menuToken + "\",\"windowId\":\"other\"}")).GetProperty("ok").GetBoolean(), "Popup ignored native parent authority.");
    Check(!(await backend.Invoke("main", "desktop.menu.popup", Resource(menuToken))).GetProperty("ok").GetBoolean(), "Unsupported popup returned success.");
});
Passed("tray pointer policies and activation streams preserve optional capabilities and cleanup");
Run(true, false, async (backend, services) =>
{
    var rgba = Convert.ToBase64String(new byte[512 * 1024]);
    var imageArgs = "{\"width\":256,\"height\":512,\"rgba\":\"" + rgba + "\"}";
    var initial = await backend.Invoke("main", "desktop.image.create", imageArgs);
    var initialToken = initial.GetProperty("value").GetProperty("token").GetString()!;
    var created = await backend.Invoke("main", "desktop.tray.create", "{\"tooltip\":\"Pixels\",\"imageToken\":\"" + initialToken + "\",\"menu\":[{\"id\":\"item\",\"text\":\"Item\",\"imageToken\":\"" + initialToken + "\"}]}");
    var trayToken = created.GetProperty("value").GetProperty("token").GetString()!;
    var owner = services.Last(); var oldIcon = owner.Tray.Image;
    await backend.Invoke("main", "desktop.resource.close", Resource(initialToken));
    var images = new List<string>();
    for (var index = 0; index < 31; index++)
        images.Add((await backend.Invoke("main", "desktop.image.create", imageArgs)).GetProperty("value").GetProperty("token").GetString()!);
    Check(!(await backend.Invoke("main", "desktop.image.create", "{\"width\":1,\"height\":1,\"rgba\":\"AQID/w==\"}")).GetProperty("ok").GetBoolean(), "Closing an image token uncharged tray-retained menu pixels.");
    var update = "{\"token\":\"" + trayToken + "\",\"imageToken\":\"" + images[0] + "\"}";
    Check(!(await backend.Invoke("main", "desktop.tray.image", update)).GetProperty("ok").GetBoolean() && ReferenceEquals(oldIcon, owner.Tray.Image), "Icon replacement dropped retained menu pixels from the quota.");
    await backend.Invoke("main", "desktop.resource.close", Resource(images[^1]));
    Check((await backend.Invoke("main", "desktop.tray.image", update)).GetProperty("ok").GetBoolean(), "Released quota did not admit icon replacement.");
    Check(!(await backend.Invoke("main", "desktop.image.create", "{\"width\":1,\"height\":1,\"rgba\":\"AQID/w==\"}")).GetProperty("ok").GetBoolean(), "Icon replacement uncharged the still-live menu icon.");
    await backend.Invoke("main", "desktop.tray.menuUpdate", "{\"token\":\"" + trayToken + "\",\"itemId\":\"item\",\"text\":\"No icon\"}");
    Check((await backend.Invoke("main", "desktop.image.create", "{\"width\":1,\"height\":1,\"rgba\":\"AQID/w==\"}")).GetProperty("ok").GetBoolean(), "Replacing the menu icon failed to release its pixel charge.");
});
Passed("retained tray menu and icon pixels stay charged through token close and state replacement");
Run(true, false, async (backend, services) =>
{
    await backend.Invoke("main", "desktop.clipboard.writeHtml", "{\"text\":\"<b>owned selection</b>\"}");
    var writer = services.Single();
    Check(!writer.Disposed, "A successful HTML write immediately disposed its selection owner.");
    Check((await backend.Invoke("main", "desktop.clipboard.readHtml", "{}")).GetProperty("value").GetString() == "<b>owned selection</b>", "Transient reads cleared the writer's committed HTML.");
    await backend.Activate("main");
    Check((await backend.Invoke("other", "desktop.clipboard.readHtml", "{}")).GetProperty("value").GetString() == "<b>owned selection</b>" && !writer.Disposed,
        "Document navigation revoked a committed clipboard selection.");
    await backend.Invoke("other", "desktop.clipboard.writeHtml", "{\"text\":\"<i>replacement</i>\"}");
    Check(writer.WrittenHtml == "<i>replacement</i>" && !writer.Disposed, "A later writer disposed the selection-owning host service.");
    await backend.Invoke("main", "desktop.clipboard.clear", "{}");
    Check((await backend.Invoke("other", "desktop.clipboard.readHtml", "{}")).GetProperty("value").ValueKind == JsonValueKind.Null,
        "Explicit clearing did not clear the owned synthetic selection.");
}, serviceFeatures: true, afterStop: (_, services) => Check(services.All(service => service.AsyncDisposalFinished), "Shutdown did not dispose the retained clipboard writer."));
Passed("application-owned clipboard writer preserves synthetic HTML across document replacement");

Run(true, false, async (backend, services) =>
{
    backend.ServiceDisposalGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    var registered = await backend.Invoke("main", "desktop.shortcuts.register", "{\"key\":\"A\",\"modifiers\":\"Control\"}");
    var owner = services.Single();
    var close = backend.Invoke("main", "desktop.resource.close", Resource(registered.GetProperty("value").GetProperty("token").GetString()!));
    await owner.DisposalStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
    Check(!close.IsCompleted && !owner.AsyncDisposalFinished && owner.RegisteredShortcut!.Disposed,
        "Resource close completed before native asynchronous cleanup.");
    backend.ServiceDisposalGate.SetResult();
    Check((await close).GetProperty("ok").GetBoolean() && owner.AsyncDisposalFinished, "Resource close did not await its own native cleanup result.");
}, serviceFeatures: true);
Passed("explicit resource close awaits native asynchronous disposal after synchronous detach");

Task? stopRelease = null;
Run(true, false, async (backend, services) =>
{
    backend.ServiceDisposalGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    await backend.Invoke("main", "desktop.menu.create", "{\"items\":[{\"id\":\"item\",\"text\":\"Item\"}]}");
    await backend.Invoke("main", "desktop.tray.create", "{\"tooltip\":\"Tray\"}");
    var registered = await backend.Invoke("main", "desktop.shortcuts.register", "{\"key\":\"A\",\"modifiers\":\"Control\"}");
    await backend.FireInvoke("main", "desktop.resource.close", Resource(registered.GetProperty("value").GetProperty("token").GetString()!));
    await services.Last().DisposalStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
    await backend.Activate("main");
    await Task.WhenAll(services.Select(service => service.DisposalStarted.Task)).WaitAsync(TimeSpan.FromSeconds(30));
    stopRelease = ReleaseWhenStopping(backend, backend.ServiceDisposalGate, services);
}, serviceFeatures: true, afterStop: (backend, services) => Check(backend.StopWasRequested && services.All(service => service.AsyncDisposalFinished),
    "Backend stop overtook removed/revoked native service cleanup."));
stopRelease!.GetAwaiter().GetResult();
Passed("navigation then immediate stop drains removed shortcut and revoked menu/tray cleanup");

var cleanupFailureObserved = false;
Task? failureRelease = null;
FakeServices? failedOwner = null;
try
{
    Run(true, false, async (backend, services) =>
    {
        backend.ServiceDisposalGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.ServiceDisposalFailure = new InvalidOperationException("synthetic asynchronous cleanup failure");
        var registered = await backend.Invoke("main", "desktop.shortcuts.register", "{\"key\":\"A\",\"modifiers\":\"Control\"}");
        failedOwner = services.Single();
        await backend.FireInvoke("main", "desktop.resource.close", Resource(registered.GetProperty("value").GetProperty("token").GetString()!));
        await failedOwner.DisposalStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await backend.Activate("main");
        failureRelease = ReleaseWhenStopping(backend, backend.ServiceDisposalGate, services);
    }, serviceFeatures: true);
}
catch (InvalidOperationException error) when (error.ToString().Contains("synthetic asynchronous cleanup failure", StringComparison.Ordinal))
{ cleanupFailureObserved = true; }
failureRelease!.GetAwaiter().GetResult();
Check(cleanupFailureObserved && failedOwner!.AsyncDisposalFinished, "An already-removed native cleanup failure was lost at shutdown.");
Passed("asynchronous cleanup failures remain observed and fail application shutdown");

Run(true, false, async (backend, services) =>
{
    backend.ServiceDisposalGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    var closing = new List<Task<JsonElement>>();
    for (var index = 0; index < 128; index++)
    {
        var key = "F" + (index % 24 + 1);
        var modifier = new[] { "None", "Alt", "Control", "Shift", "Super", "Primary" }[index / 24];
        var registered = await backend.Invoke("main", "desktop.shortcuts.register", "{\"key\":\"" + key + "\",\"modifiers\":\"" + modifier + "\"}");
        Check(registered.GetProperty("ok").GetBoolean(), "An in-bound native service owner was rejected.");
        closing.Add(backend.Invoke("main", "desktop.resource.close", Resource(registered.GetProperty("value").GetProperty("token").GetString()!)));
        await services.Last().DisposalStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }
    var excess = await backend.Invoke("main", "desktop.shortcuts.register", "{\"key\":\"A\",\"modifiers\":\"Control\"}");
    Check(!excess.GetProperty("ok").GetBoolean() && services.Count == 128 && closing.All(task => !task.IsCompleted),
        "Closing resources bypassed the active plus pending native service bound.");
    backend.ServiceDisposalGate.SetResult();
    Check((await Task.WhenAll(closing)).All(result => result.GetProperty("ok").GetBoolean()), "Pending resource close failed after releasing native cleanup.");
    Check((await backend.Invoke("main", "desktop.shortcuts.register", "{\"key\":\"A\",\"modifiers\":\"Control\"}")).GetProperty("ok").GetBoolean()
        && services.Count == 129, "Completed cleanup retained admission slots.");
}, serviceFeatures: true);
Passed("pending asynchronous cleanup retains bounded native service admission until terminal completion");
var detachFailureObserved = false;
try
{
    Run(true, false, async (backend, services) =>
    {
        backend.ShortcutDisposeFailure = new InvalidOperationException("synthetic shortcut detach failure");
        backend.ServiceDisposalGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.ServiceDisposalFailure = new InvalidOperationException("synthetic deferred service failure");
        var registered = await backend.Invoke("main", "desktop.shortcuts.register", "{\"key\":\"A\",\"modifiers\":\"Control\"}");
        var owner = services.Single();
        var close = backend.Invoke("main", "desktop.resource.close", Resource(registered.GetProperty("value").GetProperty("token").GetString()!));
        await owner.DisposalStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Check(!close.IsCompleted, "A synchronous native detach failure bypassed asynchronous resource cleanup.");
        backend.ServiceDisposalGate.SetResult();
        Check(!(await close).GetProperty("ok").GetBoolean() && owner.AsyncDisposalFinished,
            "Resource close failed before completing native asynchronous cleanup.");
    }, serviceFeatures: true);
}
catch (InvalidOperationException error) when (error.ToString().Contains("synthetic shortcut detach failure", StringComparison.Ordinal)
    && error.ToString().Contains("synthetic deferred service failure", StringComparison.Ordinal))
{ detachFailureObserved = true; }
Check(detachFailureObserved, "Shutdown lost synchronous detach or asynchronous native cleanup failure.");
Passed("failed resource detachment still awaits cleanup and preserves both failures for shutdown");

Task? rejectedRelease = null;
FakeServices? rejectedOwner = null;
var rejectedFailureObserved = false;
try
{
    Run(true, false, async (backend, services) =>
    {
        backend.ShortcutRegistrationGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.ShortcutDisposeFailure = new InvalidOperationException("synthetic rejected shortcut detach failure");
        backend.ServiceDisposalGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.ServiceDisposalFailure = new InvalidOperationException("synthetic rejected service cleanup failure");
        await backend.FireInvoke("main", "desktop.shortcuts.register", "{\"key\":\"A\",\"modifiers\":\"Control\"}");
        await backend.AfterUiTurn(() => services.Count == 1 && services[0].RegisteredShortcut is not null);
        rejectedOwner = services.Single();
        await backend.Activate("main");
        backend.ShortcutRegistrationGate.SetResult();
        await rejectedOwner.DisposalStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Check(!rejectedOwner.AsyncDisposalFinished && rejectedOwner.RegisteredShortcut!.Disposed,
            "Rejected registration skipped native detach or deferred cleanup.");
        rejectedRelease = ReleaseWhenStopping(backend, backend.ServiceDisposalGate, services);
    }, serviceFeatures: true);
}
catch (InvalidOperationException error) when (error.ToString().Contains("synthetic rejected shortcut detach failure", StringComparison.Ordinal)
    && error.ToString().Contains("synthetic rejected service cleanup failure", StringComparison.Ordinal))
{ rejectedFailureObserved = true; }
rejectedRelease!.GetAwaiter().GetResult();
Check(rejectedFailureObserved && rejectedOwner!.AsyncDisposalFinished, "Rejected native registration cleanup was not drained before shutdown.");
Passed("revoked registration detachment failures cannot bypass deferred service cleanup");

Run(true, false, async (backend, services) =>
{
    backend.ServiceCapabilitiesFailure = new InvalidOperationException("synthetic capabilities failure");
    for (var index = 0; index < 129; index++)
    {
        Check(!(await backend.Invoke("main", "desktop.clipboard.writeHtml", "{\"text\":\"rejected\"}")).GetProperty("ok").GetBoolean(),
            "A failed native capability query admitted a clipboard write.");
        Check(services.Count == index + 1 && services.All(service => service.AsyncDisposalFinished),
            "A failing capabilities getter leaked an unretained service owner or native admission slot.");
    }
    backend.ServiceCapabilitiesFailure = null;
    Check((await backend.Invoke("main", "desktop.clipboard.writeHtml", "{\"text\":\"committed synthetic HTML\"}")).GetProperty("ok").GetBoolean(),
        "Capabilities failures exhausted native service admission.");
    var writer = services.Last();
    writer.CapabilitiesFailure = new InvalidOperationException("synthetic retained capabilities failure");
    Check(!(await backend.Invoke("main", "desktop.clipboard.writeHtml", "{\"text\":\"rejected replacement\"}")).GetProperty("ok").GetBoolean()
        && !writer.Disposed, "A failed capability query disposed the established clipboard writer.");
    Check((await backend.Invoke("other", "desktop.clipboard.readHtml", "{}")).GetProperty("value").GetString() == "committed synthetic HTML",
        "A failed capability query discarded the committed synthetic selection.");
}, serviceFeatures: true, afterStop: (_, services) => Check(services.All(service => service.AsyncDisposalFinished), "A capabilities failure left native service cleanup unfinished."));
Passed("clipboard capabilities failures release only new owners and preserve the established writer");
Run(true, false, async (backend, services) =>
{
    async Task<string> PathCall(string endpoint, string arguments)
    {
        var result = await backend.Invoke("main", "desktop.path." + endpoint, arguments);
        Check(result.GetProperty("ok").GetBoolean(), "A pure path operation failed.");
        return result.GetProperty("value").GetString()!;
    }
    Check(await PathCall("join", "{\"paths\":[\"a\",\"b\",\"..\",\"c\"]}") == Path.Combine("a", "c"), "Path join did not normalize host separators and parent segments.");
    Check(await PathCall("normalize", "{\"path\":\"../a//./b/../c\"}") == Path.Combine("..", "a", "c"), "Lexical normalization changed relative authority.");
    Check(await PathCall("join", "{\"paths\":[]}") == "." && await PathCall("dirname", "{\"path\":\"file.txt\"}") == ".", "Empty or leaf paths lost their relative form.");
    Check(await PathCall("resolve", "{\"paths\":[\"nested\",\"..\",\"file.txt\"]}") == Path.Combine(AppContext.BaseDirectory, "synthetic-base", "file.txt"), "Resolution used an unconfigured base directory.");
    Check(await PathCall("relative", "{\"from\":\"a\",\"to\":\"a/b/c\"}") == Path.Combine("b", "c"), "Relative paths did not use the stable host base.");
    Check(await PathCall("basename", "{\"path\":\"a/archive.tar.gz\",\"suffix\":\".gz\"}") == "archive.tar"
        && await PathCall("extname", "{\"path\":\"a/archive.tar.gz\"}") == ".gz", "Filename operations lost .NET extension semantics.");
    Check(!(await backend.Invoke("main", "desktop.path.isAbsolute", "{\"path\":\"relative/file\"}")).GetProperty("value").GetBoolean(), "A relative path was reported fully qualified.");
    var separators = (await backend.Invoke("main", "desktop.path.separators", "{}")).GetProperty("value");
    Check(separators.GetProperty("directory").GetString() == Path.DirectorySeparatorChar.ToString()
        && separators.GetProperty("list").GetString() == Path.PathSeparator.ToString(), "Path separators did not reflect the native host.");
    Check(!(await backend.Invoke("main", "desktop.path.resolve", "{\"paths\":[\"file\"],\"baseDirectory\":\"forged\"}")).GetProperty("ok").GetBoolean(), "Guest resolution overrode its trusted base.");
    Check(!(await backend.Invoke("main", "desktop.path.join", "{\"paths\":[" + string.Join(',', Enumerable.Repeat("\"a\"", 65)) + "]}")).GetProperty("ok").GetBoolean(), "Unbounded path segments were admitted.");
    Check(services.Count == 0, "Pure path syntax created a native service or implied file access.");
});
Passed("pure host path operations preserve lexical and stable-base semantics without filesystem authority");

Run(true, false, async (backend, services) =>
{
    var created = await backend.Invoke("main", "desktop.menu.create", "{\"items\":[{\"id\":\"copy\",\"text\":\"Copy\",\"action\":\"Copy\"}]}");
    var token = created.GetProperty("value").GetProperty("token").GetString()!;
    var owner = services.Single();
    var capabilities = (await backend.Invoke("main", "desktop.menu.capabilities", Resource(token))).GetProperty("value");
    Check(capabilities.GetProperty("supportedActions").EnumerateArray().Any(action => action.GetString() == "Copy"), "Supported native menu actions were not projected.");
    await backend.Invoke("main", "desktop.menu.attach", Resource(token));
    Check(owner.Driver.Attachments.Single().Menu.Items.Single().Options.Action == MenuAction.Copy, "A native menu action was lost before attachment.");
    Check(!(await backend.Invoke("main", "desktop.menu.attachApplication", Resource(token))).GetProperty("ok").GetBoolean(), "An application menu bypassed default-empty trusted sources.");
    Check(!(await backend.Invoke("main", "desktop.menu.update", "{\"token\":\"" + token + "\",\"itemId\":\"copy\",\"text\":\"Unsupported\",\"action\":\"Hide\"}")).GetProperty("ok").GetBoolean()
        && owner.Driver.Attachments.Single().Menu.Items.Single().Options.Action == MenuAction.Copy, "An unsupported native action changed the committed menu.");
    Check(!(await backend.Invoke("main", "desktop.menu.create", "{\"items\":[{\"id\":\"separator\",\"separator\":true,\"action\":\"Copy\"}]}")).GetProperty("ok").GetBoolean(), "A separator silently discarded a native action.");
});
Passed("native menu actions advertise support and reject unsupported changes transactionally");

Run(true, false, async (backend, services) =>
{
    var created = await backend.Invoke("main", "desktop.menu.create", "{\"items\":[{\"id\":\"quit\",\"text\":\"Quit\",\"action\":\"Quit\"}]}");
    var token = created.GetProperty("value").GetProperty("token").GetString()!;
    var owner = services.Single();
    Check((await backend.Invoke("main", "desktop.menu.attachApplication", Resource(token))).GetProperty("ok").GetBoolean()
        && owner.Driver.Attachments.Single().Placement == MenuPlacement.Application, "A configured application menu did not reach native placement.");
    Check(!(await backend.Invoke("other", "desktop.menu.attachApplication", Resource(token))).GetProperty("ok").GetBoolean(), "An application menu source grant or opaque owner crossed documents.");
    await backend.Activate("main");
    await owner.DisposalFinished.WaitAsync(TimeSpan.FromSeconds(5));
    Check(owner.Disposed && owner.Driver.Attachments.Count == 0, "Navigation retained a document-owned application menu.");
}, applicationMenu: true);
Passed("application menu placement requires explicit source authority and detaches on navigation");
Run(true, false, async (backend, services) =>
{
    var created = await backend.Invoke("main", "desktop.menu.create", "{\"items\":[{\"id\":\"file\",\"text\":\"File\",\"children\":[{\"id\":\"a\",\"text\":\"A\"},{\"id\":\"b\",\"text\":\"B\"}]},{\"id\":\"help\",\"text\":\"Help\"}]}");
    var token = created.GetProperty("value").GetProperty("token").GetString()!;
    var prefix = "{\"token\":\"" + token + "\",";
    var owner = services.Single();
    await backend.Invoke("main", "desktop.menu.attach", Resource(token));
    Check((await backend.Invoke("main", "desktop.menu.insert", prefix + "\"parentId\":\"file\",\"index\":1,\"items\":[{\"id\":\"c\",\"text\":\"C\"}]}")).GetProperty("ok").GetBoolean(), "Menu insertion failed.");
    Check(owner.Driver.Attachments.Single().Menu.Items[0].Children.Select(node => node.Options.Text).SequenceEqual(new[] { "A", "C", "B" }), "Insertion did not preserve sibling order.");
    Check((await backend.Invoke("main", "desktop.menu.reorder", prefix + "\"parentId\":\"file\",\"itemIds\":[\"b\",\"a\",\"c\"]}")).GetProperty("ok").GetBoolean(), "Menu reorder failed.");
    Check((await backend.Invoke("main", "desktop.menu.remove", prefix + "\"itemId\":\"a\"}")).GetProperty("ok").GetBoolean(), "Menu removal failed.");
    Check(owner.Driver.Attachments.Single().Menu.Items[0].Children.Select(node => node.Options.Text).SequenceEqual(new[] { "B", "C" }) && owner.Menus.RetainedNodeCount == 4, "Removal retained unreachable nodes or changed siblings.");
    Check(!(await backend.Invoke("other", "desktop.menu.setItems", prefix + "\"items\":[]}")).GetProperty("ok").GetBoolean(), "Menu structure crossed opaque document ownership.");
    Check(!(await backend.Invoke("main", "desktop.menu.setItems", prefix + "\"parentId\":\"file\",\"items\":[{\"id\":\"help\"}]}")).GetProperty("ok").GetBoolean()
        && owner.Menus.RetainedNodeCount == 4, "A conflicting ID modified or leaked the graph.");
    Check(!(await backend.Invoke("main", "desktop.menu.reorder", prefix + "\"parentId\":\"file\",\"itemIds\":[\"b\",\"b\"]}")).GetProperty("ok").GetBoolean(), "An invalid permutation modified the graph.");
    owner.Driver.RejectText = "Native rejects";
    Check(!(await backend.Invoke("main", "desktop.menu.setItems", prefix + "\"items\":[{\"id\":\"rejected\",\"text\":\"Native rejects\"}]}")).GetProperty("ok").GetBoolean()
        && owner.Menus.RetainedNodeCount == 4 && owner.Driver.Attachments.Single().Menu.Items[0].Options.Text == "File", "Native failure changed the committed graph or leaked preparation nodes.");
    owner.Driver.RejectText = null;
    for (var index = 0; index < 300; index++)
        Check((await backend.Invoke("main", "desktop.menu.setItems", prefix + "\"items\":[{\"id\":\"reused\",\"text\":\"Current\"}]}")).GetProperty("ok").GetBoolean()
            && owner.Menus.RetainedNodeCount == 1, "Repeated menu replacement accumulated retired nodes or a lifetime mutation cap.");
    await backend.Activate("main");
    await owner.DisposalFinished.WaitAsync(TimeSpan.FromSeconds(5));
    Check(owner.Disposed && owner.Menus.RetainedNodeCount == 0, "Navigation retained structural menu owners.");
});
Passed("menu insert/remove/reorder/replacement enforce ownership, native rollback and bounded live graphs");

Run(true, false, async (backend, services) =>
{
    backend.MenuPopupSupport = true;
    var created = await backend.Invoke("main", "desktop.menu.create", "{\"items\":[{\"id\":\"same\",\"text\":\"Old\"}]}");
    var token = created.GetProperty("value").GetProperty("token").GetString()!;
    var owner = services.Single(); var driver = (FakePopupMenuDriver)owner.Driver;
    await backend.Invoke("main", "desktop.menu.attach", Resource(token));
    await backend.Invoke("main", "desktop.menu.popup", Resource(token));
    var oldId = driver.Popup!.Items.Single().Id;
    var listeners = owner.Menus.ActivationSubscriberCount;
    await backend.OpenStream("main", "desktop.menu.events", Resource(token));
    await backend.AfterUiTurn(() => owner.Menus.ActivationSubscriberCount == listeners + 1);
    var replace = "{\"token\":\"" + token + "\",\"items\":[{\"id\":\"same\",\"text\":\"New\"}]}";
    Check((await backend.Invoke("main", "desktop.menu.setItems", replace)).GetProperty("ok").GetBoolean() && owner.Menus.RetainedNodeCount == 2, "An active popup did not retain its exact prior node.");
    Check(!(await backend.Invoke("main", "desktop.menu.setItems", replace)).GetProperty("ok").GetBoolean() && owner.Menus.RetainedNodeCount == 2, "A pinned graph admitted an unbounded second retirement.");
    var currentId = owner.Driver.Attachments.Single().Menu.Items.Single().Id;
    Check(owner.Driver.Attachments.Single().Menu.Items.Single().Options.Enabled, "Replacement menu Enabled did not retain its default.");
    await backend.OnUi(() => owner.Driver.Activate!(currentId));
    Check((await backend.NextItem()).GetProperty("itemId").GetString() == "same", "Missing current activation.");
    // A retired native item can still activate while its popup is pinned. Only the current
    // graph may publish to the guest. A distinct following item fences this stream's FIFO.
    await backend.OnUi(() => owner.Driver.Activate!(oldId));
    await backend.OnUi(driver.ClosePopup);
    var final = replace.Replace("\"same\"", "\"sentinel\"", StringComparison.Ordinal);
    Check((await backend.Invoke("main", "desktop.menu.setItems", final)).GetProperty("ok").GetBoolean() && owner.Menus.RetainedNodeCount == 1, "Closed popup references could not be reclaimed on retry.");
    await backend.OnUi(() => owner.Driver.Activate!(owner.Driver.Attachments.Single().Menu.Items.Single().Id));
    Check((await backend.NextItem()).GetProperty("itemId").GetString() == "sentinel", "A stale popup activation matched a reused logical guest ID.");
    await backend.Invoke("main", "desktop.menu.popup", Resource(token));
    await backend.Activate("main");
    await owner.DisposalFinished.WaitAsync(TimeSpan.FromSeconds(5));
    Check(driver.PopupClosed && owner.Menus.RetainedNodeCount == 0 && owner.Menus.NativeReferenceCount == 0, "Navigation failed to close native popup pins and both graphs.");
});
Passed("popup-pinned retirement stays bounded and stale native identities cannot activate replacement IDs");

Run(true, false, async (backend, services) =>
{
    var created = await backend.Invoke("main", "desktop.tray.create", "{\"tooltip\":\"Tray\"}");
    var token = created.GetProperty("value").GetProperty("token").GetString()!;
    var prefix = "{\"token\":\"" + token + "\",";
    var owner = services.Single();
    var replacement = prefix + "\"items\":[{\"id\":\"same\",\"text\":\"Current\",\"action\":\"Copy\"}]}";
    for (var index = 0; index < 300; index++)
        Check((await backend.Invoke("main", "desktop.tray.setMenu", replacement)).GetProperty("ok").GetBoolean() && owner.Menus.RetainedNodeCount == 1,
            "Tray graph replacement accumulated nodes or depended on creation-time shape.");
    var previous = owner.Tray.Menu;
    owner.Tray.RejectMenuText = "Native rejects";
    Check(!(await backend.Invoke("main", "desktop.tray.setMenu", prefix + "\"items\":[{\"id\":\"bad\",\"text\":\"Native rejects\"}]}")).GetProperty("ok").GetBoolean()
        && ReferenceEquals(owner.Tray.Menu, previous) && owner.Menus.RetainedNodeCount == 1, "Failed native tray replacement changed its prior graph or leaked preparation.");
    Check(!(await backend.Invoke("other", "desktop.tray.setMenu", replacement)).GetProperty("ok").GetBoolean(), "Tray replacement crossed document ownership.");
    var listeners = owner.Menus.ActivationSubscriberCount;
    await backend.OpenStream("main", "desktop.tray.menuEvents", Resource(token));
    await backend.AfterUiTurn(() => owner.Menus.ActivationSubscriberCount == listeners + 1);
    Check((await backend.Invoke("main", "desktop.tray.setMenu", prefix + "\"items\":null}")).GetProperty("ok").GetBoolean()
        && owner.Tray.Menu is null && owner.Menus.RetainedNodeCount == 0 && owner.Menus.NativeReferenceCount == 0, "Removing a tray menu retained a native graph pin.");
    Check((await backend.Invoke("main", "desktop.tray.setMenu", replacement)).GetProperty("ok").GetBoolean(), "An empty tray could not receive a new graph.");
    await backend.Activate("main");
    await owner.DisposalFinished.WaitAsync(TimeSpan.FromSeconds(5));
    Check(owner.Disposed && owner.Menus.RetainedNodeCount == 0 && owner.Menus.NativeReferenceCount == 0, "Navigation retained a replaced tray graph.");
}, serviceFeatures: true);
Passed("tray graphs replace, detach and recover transactionally without lifetime node accumulation");

Run(true, false, async (backend, services) =>
{
    backend.MenuPopupSupport = true;
    var image = (await backend.Invoke("main", "desktop.image.create", "{\"width\":1,\"height\":1,\"rgba\":\"AQID/w==\"}")).GetProperty("value").GetProperty("token").GetString()!;
    var created = await backend.Invoke("main", "desktop.menu.create", "{\"items\":[{\"id\":\"old\",\"imageToken\":\"" + image + "\"}]}");
    var token = created.GetProperty("value").GetProperty("token").GetString()!;
    var owner = services.Single(); var driver = (FakePopupMenuDriver)owner.Driver;
    await backend.Invoke("main", "desktop.resource.close", Resource(image));
    await backend.Invoke("main", "desktop.menu.popup", Resource(token));
    Check((await backend.Invoke("main", "desktop.menu.setItems", "{\"token\":\"" + token + "\",\"items\":[{\"id\":\"current\"}]}")).GetProperty("ok").GetBoolean(), "Popup-backed replacement failed.");
    var large = "{\"width\":256,\"height\":512,\"rgba\":\"" + Convert.ToBase64String(new byte[512 * 1024]) + "\"}";
    for (var index = 0; index < 31; index++) Check((await backend.Invoke("main", "desktop.image.create", large)).GetProperty("ok").GetBoolean(), "Within-budget image allocation failed.");
    Check(!(await backend.Invoke("main", "desktop.image.create", large)).GetProperty("ok").GetBoolean(), "Pinned retired pixels escaped the document quota.");
    await backend.OnUi(driver.ClosePopup);
    Check((await backend.Invoke("main", "desktop.menu.reorder", "{\"token\":\"" + token + "\",\"itemIds\":[\"current\"]}")).GetProperty("ok").GetBoolean(), "A completed popup retirement could not be reclaimed.");
    Check((await backend.Invoke("main", "desktop.image.create", large)).GetProperty("ok").GetBoolean(), "Reclaimed graph pixels retained their document quota charge.");
});
Passed("retired popup graph pixels remain charged until exact native pin reclamation");
Run(true, false, async (backend, services) =>
{
    var first = (await backend.Invoke("main", "desktop.menu.create", "{\"items\":[{\"id\":\"first\"}]}" )).GetProperty("value").GetProperty("token").GetString()!;
    var second = (await backend.Invoke("main", "desktop.menu.create", "{\"items\":[{\"id\":\"second\"}]}" )).GetProperty("value").GetProperty("token").GetString()!;
    Check((await backend.Invoke("main", "desktop.menu.attach", Resource(first))).GetProperty("ok").GetBoolean(), "The first window attachment failed.");
    Check(!(await backend.Invoke("main", "desktop.menu.attach", Resource(second))).GetProperty("ok").GetBoolean()
        && services[1].Driver.Attachments.Count == 0, "Independent menu resources acquired the same window attachment.");
    await backend.Invoke("main", "desktop.menu.detach", Resource(first));
    Check((await backend.Invoke("main", "desktop.menu.attach", Resource(second))).GetProperty("ok").GetBoolean(), "Explicit detach retained the window claim.");
    Check((await backend.Invoke("main", "desktop.menu.attachApplication", Resource(first))).GetProperty("ok").GetBoolean(), "The application claim was incorrectly shared with window placement.");
    await backend.Invoke("main", "desktop.menu.detach", Resource(second));
    Check(!(await backend.Invoke("main", "desktop.menu.attachApplication", Resource(second))).GetProperty("ok").GetBoolean(), "Independent resources acquired simultaneous application menu ownership.");
    await backend.Invoke("main", "desktop.resource.close", Resource(first));
    Check((await backend.Invoke("main", "desktop.menu.attachApplication", Resource(second))).GetProperty("ok").GetBoolean(), "Closing a menu retained its global attachment claim.");
    await backend.Activate("main");
    await Task.WhenAll(services.Select(service => service.DisposalFinished)).WaitAsync(TimeSpan.FromSeconds(5));
    Check(services.All(service => service.Disposed), "Navigation retained a menu service.");
    var third = (await backend.Invoke("main", "desktop.menu.create", "{\"items\":[{\"id\":\"third\"}]}" )).GetProperty("value").GetProperty("token").GetString()!;
    Check((await backend.Invoke("main", "desktop.menu.attachApplication", Resource(third))).GetProperty("ok").GetBoolean(), "Navigation retained a stale application attachment claim.");
}, applicationMenu: true);
Passed("independent menu resources share exclusive exact-window and application attachment authority");
Run(true, false, async (backend, services) =>
{
    var baseline = await backend.Invoke("main", "desktop.notifications.send", "{\"title\":\"Title\",\"body\":\"Body\"}");
    Check(baseline.GetProperty("ok").GetBoolean() && services.Last().LastNotification is { Sound: NotificationSound.Default,
        ForegroundPresentation: NotificationForegroundPresentation.Banner, SoundName: null, IconName: null, Icon: null }, "Omitted notification options changed the existing defaults.");
    Check((await backend.Invoke("main", "desktop.notifications.send", "{\"title\":\"Title\",\"body\":\"Body\",\"sound\":\"Named\",\"soundName\":\"message-new-instant\",\"iconName\":\"dialog-information\"}")).GetProperty("ok").GetBoolean()
        && services.Last().LastNotification is { Sound: NotificationSound.Named, SoundName: "message-new-instant", IconName: "dialog-information", ApplicationId: "synthetic.app" }, "Named sound or theme icon projection changed the trusted identity.");
    Check((await backend.Invoke("main", "desktop.notifications.send", "{\"title\":\"Title\",\"body\":\"Body\",\"sound\":\"Silent\",\"foregroundPresentation\":\"Silent\"}")).GetProperty("ok").GetBoolean()
        && services.Last().LastNotification is { Sound: NotificationSound.Silent, ForegroundPresentation: NotificationForegroundPresentation.Silent }, "Silent notification choices were not projected explicitly.");
    var submitted = services.Sum(service => service.NotificationSubmissionCount);
    foreach (var suffix in new[]
    {
        "\"sound\":\"Named\"", "\"sound\":\"Named\",\"soundName\":\"\"", "\"sound\":\"Named\",\"soundName\":\" \"",
        "\"sound\":\"Default\",\"soundName\":\"Notification.Default\"", "\"sound\":\"Silent\",\"soundName\":\"sound\"",
        "\"sound\":999", "\"foregroundPresentation\":999", "\"sound\":\"Named\",\"soundName\":\"../outside.wav\"",
        "\"sound\":\"Named\",\"soundName\":\"file:///outside.wav\"", "\"iconName\":\"/outside.png\"", "\"iconName\":\"..\"",
        "\"sound\":\"Named\",\"soundName\":\"" + new string('a', 129) + "\"", "\"iconName\":\"" + new string('a', 129) + "\"",
        "\"iconName\":\"dialog-information\",\"imageToken\":\"forged\"", "\"iconPath\":\"outside.png\"", "\"iconUrl\":\"https://example.invalid/icon.png\"",
        "\"encodedIcon\":\"AQID/w==\"", "\"applicationId\":\"forged\""
    })
        Check(!(await backend.Invoke("main", "desktop.notifications.send", "{\"title\":\"Title\",\"body\":\"Body\"," + suffix + "}")).GetProperty("ok").GetBoolean(), "An invalid notification option reached submission.");
    Check(services.Sum(service => service.NotificationSubmissionCount) == submitted && services.Count == 1 && !services.Single().Disposed, "Rejected notification options changed submission ownership or disposed its retained presentation owner.");
}, serviceFeatures: true, afterStop: (_, services) => Check(services.All(service => service.AsyncDisposalFinished), "Shutdown retained a notification presentation owner."));
Passed("notification sound/presentation defaults, bounded theme names and strict option shapes preserve host identity");

Run(true, false, async (backend, services) =>
{
    var image = (await backend.Invoke("main", "desktop.image.create", "{\"width\":1,\"height\":1,\"rgba\":\"AQID/w==\"}")).GetProperty("value").GetProperty("token").GetString()!;
    var arguments = "{\"title\":\"Owned icon\",\"body\":\"Body\",\"imageToken\":\"" + image + "\"}";
    Check((await backend.Invoke("main", "desktop.notifications.send", arguments)).GetProperty("ok").GetBoolean()
        && services.Last().LastNotification?.Icon is { Width: 1, Height: 1 } icon && icon.Pixels.Span.SequenceEqual(new byte[] { 1, 2, 3, 255 }), "An owned notification icon lost its immutable pixels.");
    var submitted = services.Sum(service => service.NotificationSubmissionCount);
    Check(!(await backend.Invoke("other", "desktop.notifications.send", arguments)).GetProperty("ok").GetBoolean(), "A copied image token crossed document notification ownership.");
    var wide = (await backend.Invoke("main", "desktop.image.create", "{\"width\":257,\"height\":1,\"rgba\":\"" + Convert.ToBase64String(new byte[257 * 4]) + "\"}")).GetProperty("value").GetProperty("token").GetString()!;
    Check(!(await backend.Invoke("main", "desktop.notifications.send", "{\"title\":\"Too wide\",\"body\":\"Body\",\"imageToken\":\"" + wide + "\"}")).GetProperty("ok").GetBoolean(), "An oversized notification icon reached native submission.");
    await backend.Invoke("main", "desktop.resource.close", Resource(image));
    Check(!(await backend.Invoke("main", "desktop.notifications.send", arguments)).GetProperty("ok").GetBoolean(), "A closed image token still supplied a notification icon.");
    Check(services.Sum(service => service.NotificationSubmissionCount) == submitted && services.Count == 1 && !services.Single().Disposed, "Failed image ownership/size validation submitted a notification or revoked its presentation owner.");
}, serviceFeatures: true, afterStop: (_, services) => Check(services.All(service => service.AsyncDisposalFinished), "Shutdown retained a notification pixel-icon service."));
Passed("notification pixel icons require current opaque image ownership and 256-pixel dimension bounds");

Task? notificationStopRelease = null;
Run(true, false, async (backend, services) =>
{
    var disposalGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    backend.ServiceDisposalGate = disposalGate;
    Check((await backend.Invoke("main", "desktop.notifications.send", "{\"title\":\"Queued\",\"body\":\"Body\"}")).GetProperty("ok").GetBoolean(), "Notification submission did not produce a receipt.");
    var owner = services.Single();
    backend.ServiceDisposalGate = null;
    await backend.Invoke("main", "desktop.clipboard.readText", "{}");
    Check(services.Count == 2 && services.Last().AsyncDisposalFinished && !owner.Disposed,
        "A transient service was required to preserve the notification presentation owner.");
    await backend.OnUi(() => Check(owner.DeliverForegroundNotification() == NotificationForegroundPresentation.Banner,
        "Delayed foreground delivery after receipt and transient cleanup lost its presentation owner."));
    await backend.Activate("main");
    Check(!owner.Disposed && !owner.AsyncDisposalStarted, "Creator navigation revoked the submitted notification owner.");
    for (var index = 0; index < 129; index++)
        Check((await backend.Invoke("other", "desktop.notifications.send", "{\"title\":\"Queued again\",\"body\":\"Body\",\"foregroundPresentation\":\"Silent\"}")).GetProperty("ok").GetBoolean()
            && services.Count == 2, "Notification receipts allocated an unbounded service lifetime per submission.");
    await backend.OnUi(() => Check(owner.DeliverForegroundNotification() == NotificationForegroundPresentation.Silent,
        "A later document could not deliver through the application-owned notification presentation service."));
    notificationStopRelease = ReleaseWhenStopping(backend, disposalGate, [owner]);
}, serviceFeatures: true, afterStop: (backend, services) => Check(backend.StopWasRequested && services.All(service => service.AsyncDisposalFinished),
    "Backend pump shutdown overtook retained notification service disposal."));
notificationStopRelease!.GetAwaiter().GetResult();
Passed("delayed foreground notification delivery survives receipt, unrelated cleanup and navigation with one shutdown-drained host owner");

Run(true, false, async (backend, services) =>
{
    backend.ServiceCapabilitiesFailure = new InvalidOperationException("synthetic notification capability failure");
    for (var index = 0; index < 129; index++)
        Check(!(await backend.Invoke("main", "desktop.notifications.send", "{\"title\":\"Rejected\",\"body\":\"Body\"}")).GetProperty("ok").GetBoolean()
            && services.Count == index + 1 && services.All(service => service.AsyncDisposalFinished), "A failed notification capability getter leaked an unretained owner or quota slot.");
    backend.ServiceCapabilitiesFailure = null;
    Check((await backend.Invoke("main", "desktop.notifications.send", "{\"title\":\"Queued\",\"body\":\"Body\"}")).GetProperty("ok").GetBoolean(), "Failed capabilities exhausted notification owner admission.");
    var owner = services.Last();
    owner.CapabilitiesFailure = new InvalidOperationException("synthetic retained notification capability failure");
    Check(!(await backend.Invoke("main", "desktop.notifications.send", "{\"title\":\"Rejected\",\"body\":\"Body\"}")).GetProperty("ok").GetBoolean() && !owner.Disposed,
        "A later capability failure disposed a previously admitted notification owner.");
    await backend.OnUi(() => Check(owner.DeliverForegroundNotification() == NotificationForegroundPresentation.Banner,
        "A later capability failure destroyed a previously queued foreground delivery."));
}, serviceFeatures: true, afterStop: (_, services) => Check(services.All(service => service.AsyncDisposalFinished), "Notification capability errors leaked services beyond shutdown."));
Passed("notification capability failures release only new owners and preserve previously queued delivery");
Run(true, true, async (backend, _) =>
{
    backend.SupportsWindowFocusPolicy = false;
    Check((await backend.Invoke("main", "desktop.window.create", "{\"windowId\":\"created\"}")).GetProperty("ok").GetBoolean()
        && backend.LastWindowOptions is { InitiallyFocused: true, Focusable: true }, "Omitted window focus options changed existing guest startup defaults.");
    await backend.Session.GetWindow("created").CloseAsync();
    var count = backend.NativeWindowCreates;
    Check(!(await backend.Invoke("main", "desktop.window.create", "{\"windowId\":\"created\",\"initiallyFocused\":false}")).GetProperty("ok").GetBoolean()
        && backend.NativeWindowCreates == count, "An unsupported initial activation policy reached native window creation.");
    Check(!(await backend.Invoke("main", "desktop.window.create", "{\"windowId\":\"created\",\"focusable\":false}")).GetProperty("ok").GetBoolean()
        && backend.NativeWindowCreates == count, "An unsupported focusability policy reached native window creation.");
    backend.SupportsWindowFocusPolicy = true;
    Check((await backend.Invoke("main", "desktop.window.create", "{\"windowId\":\"created\",\"initiallyFocused\":false,\"focusable\":false}")).GetProperty("ok").GetBoolean()
        && backend.LastWindowOptions is { InitiallyFocused: false, Focusable: false }, "Explicit window focus policies were not forwarded independently.");
    Check(!(await backend.Invoke("other", "desktop.window.create", "{\"windowId\":\"unlisted\",\"initiallyFocused\":false,\"focusable\":false}")).GetProperty("ok").GetBoolean(), "Focus options bypassed finite window creation authority.");
    var parent = backend.Hosts["main"];
    parent.SupportsInitialChildFocus = false;
    Check((await backend.Invoke("main", "desktop.webview.create", ChildArgs("ordinary-child"))).GetProperty("ok").GetBoolean()
        && !parent.LastChildInitiallyFocused, "Ordinary child creation gained an implicit initial focus request.");
    var focusedChild = "{\"webViewId\":\"focus-child\",\"bounds\":{\"x\":0,\"y\":0,\"width\":20,\"height\":20},\"initiallyFocused\":true}";
    Check(!(await backend.Invoke("main", "desktop.webview.create", focusedChild)).GetProperty("ok").GetBoolean(), "An unsupported child initial focus request succeeded.");
    Check((await backend.Invoke("main", "desktop.webview.create", ChildArgs("focus-child"))).GetProperty("ok").GetBoolean(), "Unsupported child focus leaked its ID or reservation.");
    parent.SupportsInitialChildFocus = true;
    Check((await backend.Invoke("main", "desktop.webview.create", focusedChild.Replace("focus-child", "explicit-focus-child", StringComparison.Ordinal))).GetProperty("ok").GetBoolean()
        && parent.LastChildInitiallyFocused, "Explicit child initial focus did not reach the eligible-parent backend contract.");
});
Passed("guest focus creation preserves startup defaults, explicit child entry and unsupported-policy rollback");

Run(true, false, async (backend, _) =>
{
    var own = backend.Hosts["main"]; var other = backend.Hosts["other"];
    Check(!(await backend.Invoke("main", "desktop.window.focusable", "{\"windowId\":\"other\",\"value\":false}")).GetProperty("ok").GetBoolean()
        && other.FocusableMutations == 0, "An unconfigured target acquired focusability authority.");
    Check((await backend.Invoke("main", "desktop.window.focusable", "{\"value\":false}")).GetProperty("ok").GetBoolean()
        && own.ObservedFocusable == false && own.Enabled, "Changing focusability changed enabled state or missed the resolved host.");
    var info = (await backend.Invoke("main", "desktop.window.info", "{}")).GetProperty("value");
    Check((info.GetProperty("capabilities").GetInt32() & (int)WindowCapabilities.Focusable) != 0
        && !info.GetProperty("snapshot").GetProperty("focusable").GetBoolean(), "Focusability capability or observed snapshot was not projected.");
    own.WindowFeatureCapabilities &= ~WindowCapabilities.Focusable;
    own.ObservedFocusable = null;
    var mutations = own.FocusableMutations;
    Check(!(await backend.Invoke("main", "desktop.window.focusable", "{\"value\":true}")).GetProperty("ok").GetBoolean()
        && own.FocusableMutations == mutations, "An unsupported focusability capability reached native mutation.");
    info = (await backend.Invoke("main", "desktop.window.info", "{}")).GetProperty("value");
    Check(info.GetProperty("snapshot").GetProperty("focusable").ValueKind == JsonValueKind.Null, "Unknown native focusability was coerced into a boolean.");
    Check(!(await backend.Invoke("main", "desktop.window.focusable", "{\"value\":1}")).GetProperty("ok").GetBoolean(), "A nonboolean focusability argument was accepted.");
});
Passed("guest focusability mutations require scoped capability authority and preserve nullable native observation");

Run(true, false, async (backend, _) =>
{
    var host = backend.Hosts["main"];
    host.MutationGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    await backend.FireInvoke("main", "desktop.window.focusable", "{\"value\":false}");
    await host.MutationQueued.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await backend.Activate("main");
    host.MutationGate.SetResult();
    await host.MutationFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Check(host.FocusableMutations == 0 && host.ObservedFocusable == true, "A retired caller document changed focusability on a later native turn.");
});
Passed("queued focusability rechecks the exact caller document at final native admission");

Run(true, true, async (backend, _) =>
{
    var captured = backend.Hosts["other"];
    captured.MutationGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    var pending = backend.Invoke("main", "desktop.window.focusable", "{\"windowId\":\"other\",\"value\":false}");
    await captured.MutationQueued.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await backend.Session.GetWindow("other").CloseAsync();
    await backend.Session.CreateWindowAsync(new() { Id = "other" });
    var replacement = backend.Hosts["other"];
    captured.MutationGate.SetResult();
    Check(!(await pending).GetProperty("ok").GetBoolean() && captured.FocusableMutations == 0 && replacement.FocusableMutations == 0,
        "Queued focusability work crossed a closed target or reused window ID.");
    Check((await backend.Invoke("main", "desktop.window.focusable", "{\"windowId\":\"other\",\"value\":false}")).GetProperty("ok").GetBoolean()
        && replacement.ObservedFocusable == false, "Fresh authorized work could not resolve the replacement window.");
});
Passed("focusability target ownership rejects closed exact objects and permits freshly resolved authorized replacements");
Run(true, false, async (backend, services) =>
{
    var image = await AllocateImage(backend, 4);
    var about = "{\"name\":\"App\",\"version\":\"2\",\"shortVersion\":\"2.0\",\"authors\":[\"Author one\",\"Author two\"],\"comments\":\"Comment\",\"copyright\":\"Copyright\",\"license\":\"License\",\"website\":\"https://example.invalid/about\",\"websiteLabel\":\"Website\",\"credits\":\"<b>plain credits</b>\",\"iconToken\":\"" + image + "\"}";
    var created = await backend.Invoke("main", "desktop.menu.create", "{\"items\":[{\"id\":\"about\",\"text\":\"About\",\"action\":\"About\",\"imageToken\":\"" + image + "\",\"about\":" + about + "},{\"id\":\"fullscreen\",\"text\":\"Fullscreen\",\"action\":\"Fullscreen\"},{\"id\":\"services\",\"text\":\"Services\",\"action\":\"Services\"},{\"id\":\"front\",\"text\":\"Bring all to front\",\"action\":\"BringAllToFront\"}]}");
    Check(created.GetProperty("ok").GetBoolean(), "Owned About metadata or added semantic menu roles were rejected.");
    var token = created.GetProperty("value").GetProperty("token").GetString()!;
    var owner = services.Single();
    await backend.Invoke("main", "desktop.menu.attach", Resource(token));
    var entries = owner.Driver.Attachments.Single().Menu.Items;
    var metadata = entries[0].Options.About!;
    Check(metadata is { Name: "App", Version: "2", ShortVersion: "2.0", Comments: "Comment", Copyright: "Copyright", License: "License",
        Website: "https://example.invalid/about", WebsiteLabel: "Website", Credits: "<b>plain credits</b>" }
        && metadata.Authors.SequenceEqual(new[] { "Author one", "Author two" }) && ReferenceEquals(metadata.Icon, entries[0].Options.Icon), "About metadata or aliased immutable icon mapping changed.");
    var readOnly = false;
    try { ((IList<string>)metadata.Authors).Add("forged"); } catch (NotSupportedException) { readOnly = true; }
    Check(readOnly && owner.Driver.PresentedAbout is null, "Guest metadata authors stayed mutable or creating a menu opened its About panel.");
    Check(entries.Select(entry => entry.Options.Action).SequenceEqual(new[] { MenuAction.About, MenuAction.Fullscreen, MenuAction.Services, MenuAction.BringAllToFront }), "Native semantic roles were altered during projection.");
    var actions = (await backend.Invoke("main", "desktop.menu.capabilities", Resource(token))).GetProperty("value").GetProperty("supportedActions").EnumerateArray().Select(action => action.GetString()).ToArray();
    Check(new[] { "Fullscreen", "Services", "BringAllToFront" }.All(actions.Contains), "Added native roles were absent from actual supported-action reporting.");
    owner.Driver.SupportedActionSet.Remove(MenuAction.Services);
    Check(!(await backend.Invoke("main", "desktop.menu.update", "{\"token\":\"" + token + "\",\"itemId\":\"fullscreen\",\"text\":\"Unsupported\",\"action\":\"Services\"}")).GetProperty("ok").GetBoolean()
        && owner.Driver.Attachments.Single().Menu.Items[1].Options.Action == MenuAction.Fullscreen, "An unadvertised native role changed committed menu state.");
    await backend.Invoke("main", "desktop.resource.close", Resource(image));
    Check(metadata.Icon is { Width: 1, Height: 1 } && metadata.Icon.Pixels.Length == 4, "Closing the image token invalidated retained About metadata pixels.");
});
Passed("About metadata, immutable authors, owned icon aliases and additional semantic roles project without automatic presentation");

Run(true, false, async (backend, services) =>
{
    var image = await AllocateImage(backend, 4);
    Check(!(await backend.Invoke("other", "desktop.menu.create", "{\"items\":[{\"id\":\"about\",\"action\":\"About\",\"about\":{\"iconToken\":\"" + image + "\"}}]}")).GetProperty("ok").GetBoolean(), "Another document adopted a copied About icon token.");
    var oversizedIcon = await AllocateImage(backend, 257 * 4);
    foreach (var metadata in new[]
    {
        "{\"authors\":null}", "{\"authors\":[null]}", "{\"name\":\"\\u0000\"}", "{\"iconToken\":3}", "{\"icon\":[1,2,3,4]}",
        "{\"nativeHandle\":42}", "{\"website\":\"file:///outside\"}", "{\"website\":\"javascript:outside\"}", "{\"website\":\"https://user:secret@example.invalid/\"}",
        "{\"name\":\"" + new string('n', 257) + "\"}", "{\"credits\":\"" + new string('c', 16385) + "\"}",
        "{\"authors\":[" + string.Join(',', Enumerable.Repeat("\"author\"", 65)) + "]}",
        "{\"name\":\"n\",\"comments\":\"" + new string('c', 16384) + "\",\"copyright\":\"" + new string('c', 16384) + "\",\"license\":\"" + new string('l', 16384) + "\",\"credits\":\"" + new string('c', 16384) + "\"}",
        "{\"iconToken\":\"" + oversizedIcon + "\"}"
    })
        Check(!(await backend.Invoke("main", "desktop.menu.create", "{\"items\":[{\"id\":\"about\",\"action\":\"About\",\"about\":" + metadata + "}]}")).GetProperty("ok").GetBoolean(), "An invalid About payload reached native menu creation.");
    foreach (var item in new[] { "{\"id\":\"ordinary\",\"about\":{}}", "{\"id\":\"copy\",\"action\":\"Copy\",\"about\":{}}", "{\"id\":\"separator\",\"separator\":true,\"about\":{}}", "{\"id\":\"submenu\",\"children\":[],\"action\":\"About\",\"about\":{}}" })
        Check(!(await backend.Invoke("main", "desktop.menu.create", "{\"items\":[" + item + "]}")).GetProperty("ok").GetBoolean(), "A non-About leaf silently accepted About metadata.");
    Check(services.All(service => service.AsyncDisposalFinished && service.Menus.RetainedNodeCount == 0), "Failed About preparation retained native owners or graph nodes.");
});
Passed("About strict DTOs and shared metadata limits reject forged ownership, raw native data and non-About placements");

Run(true, false, async (backend, services) =>
{
    backend.MenuPopupSupport = true;
    var original = await AllocateImage(backend, 4);
    var replacement = await AllocateImage(backend, 4);
    var created = await backend.Invoke("main", "desktop.menu.create", "{\"items\":[{\"id\":\"about\",\"text\":\"About\",\"action\":\"About\",\"imageToken\":\"" + original + "\",\"about\":{\"iconToken\":\"" + original + "\"}}]}");
    Check(created.GetProperty("ok").GetBoolean(), "Omitted About authors did not retain their empty-list default.");
    var token = created.GetProperty("value").GetProperty("token").GetString()!;
    var owner = services.Single(); var driver = (FakePopupMenuDriver)owner.Driver;
    await backend.Invoke("main", "desktop.menu.attach", Resource(token));
    await backend.Invoke("main", "desktop.resource.close", Resource(original));
    await FillImageBudget(backend, 16 * 1024 * 1024 - 12);
    var allowance = await AllocateImage(backend, 4);
    Check(!(await backend.Invoke("main", "desktop.image.create", ImageArgs(4))).GetProperty("ok").GetBoolean(), "Aliased row/About pixels were not charged exactly once.");
    await backend.Invoke("main", "desktop.resource.close", Resource(allowance));
    await backend.Invoke("main", "desktop.menu.popup", Resource(token));
    var popup = driver.Popup!;
    await backend.OnUi(() => driver.OpenAbout(popup, popup.Items.Single().Id));
    await backend.OnUi(driver.ClosePopup);
    Check(driver.PresentedAbout?.Icon is not null, "Closing a popup discarded its still-open About presentation.");
    var update = "{\"token\":\"" + token + "\",\"itemId\":\"about\",\"text\":\"New About\",\"action\":\"About\",\"about\":{\"iconToken\":\"" + replacement + "\"}}";
    owner.Driver.RejectText = "New About";
    Check(!(await backend.Invoke("main", "desktop.menu.update", update)).GetProperty("ok").GetBoolean()
        && ReferenceEquals(owner.Driver.Attachments.Single().Menu.Items.Single().Options.About!.Icon, driver.PresentedAbout!.Icon), "Native replacement failure discarded prior About state.");
    owner.Driver.RejectText = null;
    Check((await backend.Invoke("main", "desktop.menu.update", update)).GetProperty("ok").GetBoolean(), "Within-budget About icon replacement failed after rollback.");
    Check(!(await backend.Invoke("main", "desktop.image.create", ImageArgs(4))).GetProperty("ok").GetBoolean(), "An open About panel's original same-node icon escaped the pixel budget.");
    await backend.Invoke("main", "desktop.resource.close", Resource(replacement));
    await AllocateImage(backend, 4);
    await backend.OnUi(driver.CloseAbout);
    await backend.Invoke("main", "desktop.menu.reorder", "{\"token\":\"" + token + "\",\"itemIds\":[\"about\"]}");
    await AllocateImage(backend, 4);
    Check(!(await backend.Invoke("main", "desktop.image.create", ImageArgs(4))).GetProperty("ok").GetBoolean(), "Closing the native About pin refunded pixel quota more than once.");
});
Passed("same-node About replacement keeps exact popup-to-panel pixels charged through rollback, token close and native panel release");

Run(true, false, async (backend, services) =>
{
    var nativeCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    backend.ServiceDisposalGate = nativeCleanup;
    var icon = await AllocateImage(backend, 4);
    var created = await backend.Invoke("main", "desktop.menu.create", "{\"items\":[{\"id\":\"about\",\"action\":\"About\",\"about\":{\"iconToken\":\"" + icon + "\"}}]}");
    var token = created.GetProperty("value").GetProperty("token").GetString()!;
    var owner = services.Single();
    backend.ServiceDisposalGate = null;
    await backend.Invoke("main", "desktop.menu.attach", Resource(token));
    await backend.OnUi(() => { var snapshot = owner.Driver.Attachments.Single().Menu; owner.Driver.OpenAbout(snapshot, snapshot.Items.Single().Id); });
    await backend.Invoke("main", "desktop.resource.close", Resource(icon));
    var secondIcon = await AllocateImage(backend, 4);
    var second = (await backend.Invoke("main", "desktop.menu.create", "{\"items\":[{\"id\":\"item\",\"text\":\"Item\"}]}")).GetProperty("value").GetProperty("token").GetString()!;
    await FillImageBudget(backend, 16 * 1024 * 1024 - 8);
    var closing = await backend.StartInvoke("main", "desktop.resource.close", Resource(token));
    try
    {
        await owner.DisposalStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await backend.Cancel("main", closing.Id);
        Check(!owner.Disposed && owner.Driver.PresentedAbout?.Icon is not null, "The deferred native cleanup fixture discarded its payload before terminal completion.");
        Check(!(await backend.Invoke("main", "desktop.resource.close", Resource(token))).GetProperty("ok").GetBoolean(), "A duplicate close succeeded while its native payload was pending.");
        Check(!(await backend.Invoke("other", "desktop.resource.close", Resource(token))).GetProperty("ok").GetBoolean(), "A foreign close adopted a pending resource charge.");
        Check(!(await backend.Invoke("main", "desktop.image.create", ImageArgs(4))).GetProperty("ok").GetBoolean(), "Cancelled reply or failed close refunded pending native pixels early.");
        Check(!(await backend.Invoke("main", "desktop.menu.update", "{\"token\":\"" + second + "\",\"itemId\":\"item\",\"text\":\"Item\",\"imageToken\":\"" + secondIcon + "\"}")).GetProperty("ok").GetBoolean(), "Resize ignored pixels retained by asynchronous removal.");
    }
    finally { nativeCleanup.TrySetResult(); }
    await closing.Completion.WaitAsync(TimeSpan.FromSeconds(5));
    await owner.DisposalFinished.WaitAsync(TimeSpan.FromSeconds(5));
    Check(owner.Disposed && owner.Driver.PresentedAbout is null && owner.Menus.NativeReferenceCount == 0, "Cleanup completion preceded actual native About payload release.");
    await AllocateImage(backend, 4);
    Check(!(await backend.Invoke("main", "desktop.resource.close", Resource(token))).GetProperty("ok").GetBoolean()
        && !(await backend.Invoke("main", "desktop.image.create", ImageArgs(4))).GetProperty("ok").GetBoolean(), "Repeated removal refunded quota twice or left a negative pending charge.");
});
Passed("cancelled fire-and-forget close keeps active pixel budget until native About cleanup terminal and refunds exactly once");

var failedPixelCleanupObserved = false;
try
{
    Run(true, false, async (backend, services) =>
    {
        var nativeCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.ServiceDisposalGate = nativeCleanup;
        backend.ServiceDisposalFailure = new InvalidOperationException("synthetic About native cleanup failure");
        var icon = await AllocateImage(backend, 4);
        var created = await backend.Invoke("main", "desktop.menu.create", "{\"items\":[{\"id\":\"about\",\"action\":\"About\",\"about\":{\"iconToken\":\"" + icon + "\"}}]}");
        var token = created.GetProperty("value").GetProperty("token").GetString()!;
        var owner = services.Single();
        await backend.Invoke("main", "desktop.resource.close", Resource(icon));
        await FillImageBudget(backend, 16 * 1024 * 1024 - 4);
        var close = backend.Invoke("main", "desktop.resource.close", Resource(token));
        try
        {
            await owner.DisposalStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Check(!(await backend.Invoke("main", "desktop.image.create", ImageArgs(4))).GetProperty("ok").GetBoolean(), "A pending cleanup failure released its payload charge before native termination.");
        }
        finally { nativeCleanup.TrySetResult(); }
        Check(!(await close).GetProperty("ok").GetBoolean() && owner.Disposed && owner.AsyncDisposalFinished, "A failed native cleanup completed before payload teardown.");
        await AllocateImage(backend, 4);
        Check(!(await backend.Invoke("main", "desktop.image.create", ImageArgs(4))).GetProperty("ok").GetBoolean(), "A failed cleanup refunded payload pixels more than once.");
    });
}
catch (InvalidOperationException error) when (error.ToString().Contains("synthetic About native cleanup failure", StringComparison.Ordinal)) { failedPixelCleanupObserved = true; }
Check(failedPixelCleanupObserved, "Removed payload cleanup errors disappeared before application shutdown.");
Passed("native cleanup failure preserves pending pixel charge until terminal and remains observable at shutdown");
Console.WriteLine($"PASS {groups} desktop guest binding groups (headless managed/native-AOT consumer)");

void Passed(string name)
{
    groups++;
    Console.WriteLine("PASS " + name);
}

static string Resource(string token) => "{\"token\":\"" + token + "\"}";
static string ImageArgs(int bytes) => "{\"width\":1,\"height\":" + (bytes / 4) + ",\"rgba\":\"" + Convert.ToBase64String(new byte[bytes]) + "\"}";
static async Task<string> AllocateImage(TestBackend backend, int bytes)
{
    var result = await backend.Invoke("main", "desktop.image.create", ImageArgs(bytes));
    Check(result.GetProperty("ok").GetBoolean(), "An in-budget synthetic image allocation failed.");
    return result.GetProperty("value").GetProperty("token").GetString()!;
}
static async Task FillImageBudget(TestBackend backend, int bytes)
{
    while (bytes != 0) { var count = Math.Min(bytes, 512 * 1024); await AllocateImage(backend, count); bytes -= count; }
}
static string ChildArgs(string id, string? url = null) => "{\"webViewId\":\"" + id + "\",\"bounds\":{\"x\":0,\"y\":0,\"width\":20,\"height\":20}" + (url is null ? "}" : ",\"url\":\"" + url + "\"}");
static string MoveArgs(string id, string destination) => "{\"webViewId\":\"" + id + "\",\"destinationWindowId\":\"" + destination + "\",\"bounds\":{\"x\":0,\"y\":0,\"width\":20,\"height\":20}}";
static string EventArgs(string name, string target = "{\"kind\":\"Window\"}") =>
    "{\"name\":\"" + name + "\",\"payload\":{\"value\":1},\"target\":" + target + "}";
static int Delivered(JsonElement response)
{
    Check(response.GetProperty("ok").GetBoolean(), "The event emission failed unexpectedly.");
    return response.GetProperty("value").GetProperty("delivered").GetInt32();
}
static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
static async Task ReleaseWhenStopping(TestBackend backend, TaskCompletionSource gate, List<FakeServices> services)
{
    try
    {
        var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = backend.Session.StoppingToken.Register(() => stopping.TrySetResult());
        await stopping.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Check(backend.Session.State == DesktopSessionState.Stopping, "Cleanup must still be pending during shutdown.");
        Check(!backend.StopWasRequested && services.All(service => !service.AsyncDisposalFinished), "Native pump stop preceded pending cleanup completion.");
    }
    finally { gate.TrySetResult(); }
}
static void Run(bool grant, bool crossWindow, Func<TestBackend, List<FakeServices>, Task> test, bool appEvents = false, bool serviceFeatures = false,
    Action<TestBackend, List<FakeServices>>? afterStop = null, bool applicationMenu = false)
{
    using var backend = new TestBackend();
    var services = new List<FakeServices>();
    var clipboard = new FakeClipboardSelection();
    var bindings = new DesktopGuestBindings(new()
    {
        ApplicationId = "synthetic.app",
        ApplicationEventSources = appEvents ? new[] { "main" } : [],
        ApplicationMenuSources = applicationMenu ? new[] { "main" } : [],
        PathBaseDirectory = Path.Combine(AppContext.BaseDirectory, "synthetic-base"),
        WindowAccess = crossWindow ? new Dictionary<string, IReadOnlyCollection<string>> { ["main"] = new[] { "other", "created" } }
            : new Dictionary<string, IReadOnlyCollection<string>>(),
        CreateServices = dispatcher =>
        {
            var value = new FakeServices(dispatcher, serviceFeatures, clipboard, backend.MenuPopupSupport) { RegistrationGate = backend.ShortcutRegistrationGate,
                DisposalGate = backend.ServiceDisposalGate, DisposalFailure = backend.ServiceDisposalFailure,
                ShortcutDisposeFailure = backend.ShortcutDisposeFailure, CapabilitiesFailure = backend.ServiceCapabilitiesFailure };
            services.Add(value); return value;
        }
    });
    var builder = DesktopApplication.CreateBuilder(backend);
    builder.ExitOnLastWindowClose = false;
    bindings.Register(builder.Endpoints);
    builder.Permissions.AllowBackend("relay", "desktop.app.info");
    builder.Lifecycles.Add(bindings);
    if (grant)
        foreach (var name in new[] { "app.info", "window.title", "image.create", "image.info", "image.pixels",
            "resource.close", "tray.create", "tray.update", "tray.image", "tray.events", "tray.rectangle", "webview.navigate", "menu.create", "menu.attach",
            "app.capabilities", "app.monitors", "app.currentMonitor", "app.monitorFromPoint", "app.show", "app.hide", "app.restart", "webview.browsingData", "webview.clearBrowsingData" })
            builder.Permissions.AllowLocal("desktop." + name);
    if (grant)
        foreach (var name in new[] { "window.interactionCapabilities", "window.cursor", "window.cursorConfinement", "window.owner", "window.progress",
            "webview.presentationCapabilities", "webview.userAgent", "webview.background", "webview.print", "clipboard.clear", "path.knownDirectory",
            "dialog.message", "dialog.file", "events.listen", "events.emit", "window.create", "webview.create", "webview.list",
            "webview.bounds", "webview.visible", "webview.reparent", "webview.close", "clipboard.readText", "clipboard.readHtml",
            "clipboard.readImage", "clipboard.writeText", "clipboard.writeHtml", "clipboard.writeImage", "notifications.send", "shortcuts.register", "shortcuts.events" })
            builder.Permissions.AllowLocal("desktop." + name);
    if (grant)
        foreach (var name in new[] { "menu.capabilities", "menu.popup", "tray.interactionCapabilities", "tray.menuPolicy", "tray.menuAttached",
            "tray.menuUpdate", "tray.pointerEvents", "tray.menuEvents", "menu.update", "menu.detach", "menu.attachApplication", "window.focusable", "window.info",
            "path.separators", "path.join", "path.resolve", "path.normalize", "path.relative", "path.dirname", "path.basename", "path.extname", "path.isAbsolute" }) builder.Permissions.AllowLocal("desktop." + name);
    if (grant)
        foreach (var name in new[] { "menu.setItems", "menu.insert", "menu.remove", "menu.reorder", "menu.events", "tray.setMenu" }) builder.Permissions.AllowLocal("desktop." + name);
    using var app = builder.Build();
    app.Run(async session =>
    {
        backend.Session = session;
        backend.Bindings = bindings;
        await session.CreateWindowAsync(new() { Id = "main" });
        await session.CreateWindowAsync(new() { Id = "other" });
        await backend.Activate("main"); await backend.Activate("other");
        await test(backend, services);
        await session.StopAsync();
    });
    afterStop?.Invoke(backend, services);
}

sealed class TestBackend : IDesktopBackend, IDesktopEnvironmentHost, IDisposable
{
    private readonly AutoResetEvent wake = new(false);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> pending = new();
    private readonly ConcurrentDictionary<string, List<byte>> binary = new();
    private readonly ConcurrentDictionary<string, TestEventStream> eventStreams = new();
    private QueuedUiDispatcher dispatcher = null!;
    private volatile bool stopped;
    private int nextId;
    public Dictionary<string, TestWindow> Hosts { get; } = new(StringComparer.Ordinal);
    public DesktopSession Session { get; set; } = null!;
    public DesktopGuestBindings Bindings { get; set; } = null!;
    public TestWindow? LastChild { get; private set; }
    public TaskCompletionSource? ShortcutRegistrationGate { get; set; }
    public TaskCompletionSource? ServiceDisposalGate { get; set; }
    public Exception? ServiceDisposalFailure { get; set; }
    public Exception? ShortcutDisposeFailure { get; set; }
    public Exception? ServiceCapabilitiesFailure { get; set; }
    public bool MenuPopupSupport { get; set; }
    public bool StopWasRequested { get; private set; }
    public bool SupportsWindowFocusPolicy { get; set; } = true;
    public int NativeWindowCreates { get; private set; }
    public WindowOptions? LastWindowOptions { get; private set; }
    public WebViewOptions? LastWindowWebOptions { get; private set; }
    private readonly System.Threading.Channels.Channel<JsonElement> events = System.Threading.Channels.Channel.CreateUnbounded<JsonElement>();
    public Task<JsonElement> NextItem() => events.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));

    // Observe fake state on its owner thread, once at registration and after each UI turn.
    private readonly List<(Func<bool> Condition, TaskCompletionSource Ready)> observers = [];
    public async Task AfterUiTurn(Func<bool> condition)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await OnUi(() =>
        {
            if (condition()) ready.SetResult();
            else observers.Add((condition, ready));
        });
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }
    public bool Visible { get; private set; } = true;
    public DesktopCapabilities EnvironmentCapabilities { get; set; } = DesktopCapabilities.Monitors | DesktopCapabilities.ApplicationVisibility
        | DesktopCapabilities.CurrentMonitor | DesktopCapabilities.MonitorFromPoint;
    public DesktopCapabilities Capabilities => EnvironmentCapabilities;
    public IWindowHost? LastMonitorWindow { get; private set; }
    public ValueTask<DesktopMonitor?> GetCurrentMonitorAsync(IWindowHost window)
    {
        LastMonitorWindow = window; return ValueTask.FromResult<DesktopMonitor?>(SyntheticMonitor);
    }
    public ValueTask<DesktopMonitor?> GetMonitorFromPointAsync(PhysicalPoint point) =>
        ValueTask.FromResult<DesktopMonitor?>(point.X is >= 0 and < 1920 && point.Y is >= 0 and < 1080 ? SyntheticMonitor : null);
    private static DesktopMonitor SyntheticMonitor => new("primary", new(0, 0), new(1920, 1080), new(0, 0), new(1920, 1040), 1.5, true);
    public ValueTask<IReadOnlyList<DesktopMonitor>> GetMonitorsAsync() => ValueTask.FromResult<IReadOnlyList<DesktopMonitor>>(
        new[] { new DesktopMonitor("primary", new(0, 0), new(1920, 1080), new(0, 0), new(1920, 1040), 1.5, true) });
    public ValueTask ShowApplicationAsync() { Visible = true; return ValueTask.CompletedTask; }
    public ValueTask HideApplicationAsync() { Visible = false; return ValueTask.CompletedTask; }
    public void Run(DesktopBackendContext context)
    {
        dispatcher = new QueuedUiDispatcher(() => wake.Set());
        context.Start(dispatcher, new Uri("https://netwiv.localhost/"));
        while (!stopped)
        {
            if (!wake.WaitOne(TimeSpan.FromSeconds(30))) throw new TimeoutException("No UI wake or stop request.");
            dispatcher.Drain();
            for (var i = observers.Count - 1; i >= 0; i--)
            {
                var observer = observers[i];
                if (!observer.Condition()) continue;
                observers.RemoveAt(i);
                observer.Ready.SetResult();
            }
        }
        context.Stopping(); context.Stopped();
    }
    public ValueTask<IWindowHost> CreateWindowAsync(WindowOptions window, WebViewOptions webView, WebViewCallbacks callbacks,
        CancellationToken beforeAdmission = default)
    {
        LastWindowOptions = window; LastWindowWebOptions = webView;
        NativeWindowCreates++;
        var host = new TestWindow(callbacks, Receive) { ChildCreated = child => LastChild = child, NativeDispatch = OnUi,
            ObservedFocusable = window.Focusable };
        Hosts[window.Id] = host; return ValueTask.FromResult<IWindowHost>(host);
    }
    public void RequestStop() { StopWasRequested = true; stopped = true; wake.Set(); }
    public async ValueTask OnUi(Action action) => await dispatcher.InvokeAsync(() => { action(); return true; });
    public ValueTask Activate(string window) => ActivateView(Hosts[window]);
    public async ValueTask ActivateView(TestWindow host) => await OnUi(() =>
    {
        host.Activation = host.Callbacks.CommitDocument(new Uri("https://netwiv.localhost/index.html"), Guid.NewGuid().ToString("N"));
    });
    public Task<JsonElement> Invoke(string window, string endpoint, string args) => InvokeView(Hosts[window], endpoint, args);
    public async ValueTask FireInvoke(string window, string endpoint, string args) => await OnUi(() =>
        Send(window, Interlocked.Increment(ref nextId).ToString(), endpoint, args, "invoke"));
    public async Task<(string Id, Task<JsonElement> Completion)> StartInvoke(string window, string endpoint, string args)
    {
        var id = Interlocked.Increment(ref nextId).ToString();
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = completion;
        await OnUi(() => Send(window, id, endpoint, args, "invoke"));
        return (id, completion.Task);
    }
    public async Task<JsonElement> InvokeView(TestWindow host, string endpoint, string args)
    {
        var id = Interlocked.Increment(ref nextId).ToString();
        var result = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = result;
        await OnUi(() => Send(host, id, endpoint, args, "invoke"));
        return await result.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }
    public async ValueTask SendThenNavigate(string window, string endpoint, string args) => await OnUi(() =>
    {
        Send(window, Interlocked.Increment(ref nextId).ToString(), endpoint, args, "invoke");
        dispatcher.Post(() =>
        {
            var host = Hosts[window];
            host.Activation = host.Callbacks.CommitDocument(new Uri("https://netwiv.localhost/next.html"), Guid.NewGuid().ToString("N"));
        });
    });
    public async Task<byte[]> Binary(string window, string endpoint, string args)
    {
        var id = Interlocked.Increment(ref nextId).ToString();
        var result = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = result; binary[id] = [];
        await OnUi(() => Send(window, id, endpoint, args, "stream"));
        var terminal = await result.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (!terminal.GetProperty("ok").GetBoolean()) throw new InvalidOperationException("Binary stream failed.");
        binary.TryRemove(id, out var bytes); return bytes!.ToArray();
    }
    public async Task<string> OpenStream(string window, string endpoint, string args)
    {
        var id = Interlocked.Increment(ref nextId).ToString();
        await OnUi(() => Send(window, id, endpoint, args, "stream")); return id;
    }
    public async Task<TestEventStream> OpenEvents(TestWindow host, string args, int credits = 2, bool waitReady = true, string endpoint = "desktop.events.listen")
    {
        var id = Interlocked.Increment(ref nextId).ToString();
        var state = new TestEventStream(id, host); eventStreams[id] = state;
        await OnUi(() => Send(host, id, endpoint, args, "stream", credits));
        if (waitReady) await state.Ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        return state;
    }
    public async Task<TestEventStream> OpenEventsThenNavigate(TestWindow host, string args)
    {
        var id = Interlocked.Increment(ref nextId).ToString();
        var state = new TestEventStream(id, host); eventStreams[id] = state;
        await OnUi(() =>
        {
            Send(host, id, "desktop.events.listen", args, "stream");
            host.Activation = host.Callbacks.CommitDocument(new Uri("https://netwiv.localhost/next.html"), Guid.NewGuid().ToString("N"));
        });
        return state;
    }
    public async ValueTask CancelEvents(TestEventStream stream) => await OnUi(() => Send(stream.Host, stream.Id, "", "{}", "cancel"));
    public async ValueTask Acknowledge(TestEventStream stream, long sequence) => await OnUi(() =>
    {
        var activation = stream.Host.Activation;
        var json = $$"""{"type":"credit","version":1,"id":"{{stream.Id}}","sequence":"{{sequence}}","epoch":"{{activation.Epoch}}","capability":"{{activation.Capability}}"}""";
        stream.Host.Callbacks.MessageReceived(new(json, new Uri("https://netwiv.localhost/index.html"), NativeFrameKind.MainFrame));
    });
    public async ValueTask Cancel(string window, string id) => await OnUi(() => Send(window, id, "", "{}", "cancel"));
    private void Send(string window, string id, string endpoint, string args, string kind)
        => Send(Hosts[window], id, endpoint, args, kind);
    private static void Send(TestWindow host, string id, string endpoint, string args, string kind, int credits = 2)
    {
        var activation = host.Activation;
        var json = $$"""{"type":"{{kind}}","version":1,"id":"{{id}}","endpoint":"{{endpoint}}","epoch":"{{activation.Epoch}}","capability":"{{activation.Capability}}","credits":{{credits}},"args":{{args}}} """;
        host.Callbacks.MessageReceived(new(json, new Uri("https://netwiv.localhost/index.html"), NativeFrameKind.MainFrame));
    }
    private void Receive(string script)
    {
        const string marker = "__NETWIV_DESKTOP__?.receive(";
        var start = script.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0) return;
        start += marker.Length; var end = script.LastIndexOf(");}", StringComparison.Ordinal);
        if (end <= start) return;
        try
        {
            using var json = JsonDocument.Parse(script[start..end]);
            var root = json.RootElement; var kind = root.GetProperty("type").GetString();
            if (!root.TryGetProperty("id", out var idValue)) return;
            var id = idValue.GetString()!;
            if (kind == "stream-item")
            {
                if (root.TryGetProperty("data", out var data)) binary[id].AddRange(Convert.FromBase64String(data.GetString()!));
                else if (!eventStreams.ContainsKey(id)) events.Writer.TryWrite(root.GetProperty("value").Clone());
                if (eventStreams.TryGetValue(id, out var stream))
                {
                    var frame = root.GetProperty("value");
                    if (frame.ValueKind == JsonValueKind.String) stream.Publish(frame.Clone());
                    else if (frame.GetProperty("kind").GetString() == "Ready") stream.Ready.TrySetResult();
                    else stream.Publish(frame.GetProperty("event").Clone());
                }
            }
            if (kind == "stream-end" && eventStreams.TryGetValue(id, out var ended)) ended.Terminal.TrySetResult(root.Clone());
            if (kind is "result" or "stream-end" && pending.TryRemove(id, out var completion)) completion.TrySetResult(root.Clone());
        }
        catch (JsonException) { /* Best-effort closed-document notifications use script literals, not JSON results. */ }
    }
    public void Dispose() => wake.Dispose();
}

sealed class TestEventStream(string id, TestWindow host)
{
    public string Id { get; } = id;
    public TestWindow Host { get; } = host;
    public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<JsonElement> Terminal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly System.Threading.Channels.Channel<JsonElement> items = System.Threading.Channels.Channel.CreateUnbounded<JsonElement>();
    public bool IsEmpty => !items.Reader.TryPeek(out _);
    public void Publish(JsonElement item) => items.Writer.TryWrite(item);
    public Task<JsonElement> Read() => items.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
}

sealed class TestConfinement : ICursorConfinement
{
    private readonly TaskCompletionSource<bool> activation = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public CursorConfinementState State { get; private set; }
    public Task<bool> Activation => activation.Task;
    public Task Completion => completion.Task;
    public volatile bool Disposed;
    public void Activate() { State = CursorConfinementState.Active; activation.TrySetResult(true); }
    public void Release() { State = CursorConfinementState.Released; activation.TrySetResult(false); completion.TrySetResult(); }
    public ValueTask DisposeAsync() { Disposed = true; Release(); return ValueTask.CompletedTask; }
}

sealed class TestWindow(WebViewCallbacks callbacks, Action<string> receive) : IWindowHost, IChildWebViewHost, IChildWebViewFactory,
    INativeWindowHandle, IWebViewBrowsingDataHost, ICursorConfinementHost, IWindowInteractionHost, IWebViewAppearanceHost, IWebViewPrintHost, IWebViewFeaturesHost, IWindowFeaturesHost
{
    public WebViewCallbacks Callbacks { get; } = callbacks;
    public DocumentActivation Activation { get; set; } = null!;
    public string Title { get; private set; } = "Initial";
    public nint Handle => 1;
    public string Platform => "test";
    public BrowsingDataKinds SupportedDataKinds => BrowsingDataKinds.Cookies | BrowsingDataKinds.Cache;
    public BrowsingDataKinds ClearedData { get; private set; }
    public ValueTask ClearBrowsingDataAsync(BrowsingDataKinds kinds) { ClearedData = kinds; return ValueTask.CompletedTask; }
    public WindowInteractionCapabilities InteractionCapabilities { get; set; } = (WindowInteractionCapabilities)8191;
    WindowInteractionCapabilities IWindowInteractionHost.Capabilities => InteractionCapabilities;
    public TestConfinement? Confinement { get; private set; }
    public ICursorConfinement RequestCursorConfinement(CancellationToken lifetime) => Confinement = new();
    WebViewAppearanceCapabilities IWebViewAppearanceHost.Capabilities => WebViewAppearanceCapabilities.UserAgent | WebViewAppearanceCapabilities.BackgroundColor;
    WebViewPrintCapabilities IWebViewPrintHost.Capabilities => WebViewPrintCapabilities.SystemDialog;
    WebViewCapabilities IWebViewFeaturesHost.Capabilities => WebViewCapabilities.Reparent;
    public ValueTask<WebViewSnapshot> GetSnapshotAsync() => ValueTask.FromResult(new WebViewSnapshot(NavigatedTo, false, false, false, 1, null));
    public ValueTask ReloadAsync() => throw new NotSupportedException();
    public ValueTask StopAsync() => throw new NotSupportedException();
    public ValueTask GoBackAsync() => throw new NotSupportedException();
    public ValueTask GoForwardAsync() => throw new NotSupportedException();
    public ValueTask SetZoomAsync(double factor) => throw new NotSupportedException();
    public ValueTask SetDevToolsAsync(bool open) => throw new NotSupportedException();
    public WindowCapabilities WindowFeatureCapabilities { get; set; } = WindowCapabilities.Focusable | WindowCapabilities.Focus | WindowCapabilities.Visibility;
    WindowCapabilities IWindowFeaturesHost.Capabilities => WindowFeatureCapabilities;
    public bool? ObservedFocusable { get; set; } = true;
    public int FocusableMutations { get; private set; }
    public bool Enabled { get; private set; } = true;
    ValueTask<WindowSnapshot> IWindowFeaturesHost.GetSnapshotAsync() => ValueTask.FromResult(new WindowSnapshot(new(0, 0), new(100, 100), new(100, 100),
        1, WindowState.Normal, Visible, false, true, true, false, Enabled) { Focusable = ObservedFocusable });
    public ValueTask SetFocusableAsync(bool focusable) => NativeMutation(() => { ObservedFocusable = focusable; FocusableMutations++; });
    public ValueTask SetEnabledAsync(bool enabled) { Enabled = enabled; return ValueTask.CompletedTask; }
    public ValueTask SetClientSizeAsync(LogicalSize size) => ValueTask.CompletedTask;
    public ValueTask SetPositionAsync(PhysicalPoint position) => ValueTask.CompletedTask;
    public ValueTask SetSizeConstraintsAsync(WindowSizeConstraints constraints) => ValueTask.CompletedTask;
    public ValueTask SetStateAsync(WindowState state) => ValueTask.CompletedTask;
    public ValueTask SetDecorationsAsync(bool decorated) => ValueTask.CompletedTask;
    public ValueTask SetResizableAsync(bool resizable) => ValueTask.CompletedTask;
    public ValueTask SetAlwaysOnTopAsync(bool alwaysOnTop) => ValueTask.CompletedTask;
    public ValueTask CenterAsync() => ValueTask.CompletedTask;
    public ValueTask SetEffectsAsync(WindowEffect effect) => ValueTask.CompletedTask;
    public CursorIcon Cursor { get; private set; }
    public IWindowHost? NativeOwner { get; private set; }
    public TaskbarProgress? Progress { get; private set; }
    public RgbaColor? Background { get; private set; }
    public string? UserAgent { get; private set; }
    public int PrintRequests { get; private set; }
    public ValueTask SetCursorAsync(CursorIcon icon) { Cursor = icon; return ValueTask.CompletedTask; }
    public ValueTask SetCursorVisibleAsync(bool visible) => ValueTask.CompletedTask;
    public ValueTask SetCursorPositionAsync(PhysicalPoint clientPosition) => ValueTask.CompletedTask;
    public ValueTask SetCursorGrabAsync(CursorGrabMode mode) => ValueTask.CompletedTask;
    public ValueTask SetHitTestVisibleAsync(bool visible) => ValueTask.CompletedTask;
    public ValueTask BeginMoveDragAsync() => ValueTask.CompletedTask;
    public ValueTask BeginResizeDragAsync(ResizeEdge edge) => ValueTask.CompletedTask;
    public ValueTask SetAttentionAsync(UserAttentionKind kind, bool requested) => ValueTask.CompletedTask;
    public ValueTask SetTaskbarProgressAsync(TaskbarProgress progress) { Progress = progress; return ValueTask.CompletedTask; }
    public ValueTask SetBadgeAsync(string? text) => ValueTask.CompletedTask;
    public ValueTask SetVisibleOnAllWorkspacesAsync(bool visible) => ValueTask.CompletedTask;
    public ValueTask SetTitleBarStyleAsync(WindowTitleBarStyle style) => ValueTask.CompletedTask;
    public ValueTask SetOwnerAsync(IWindowHost? owner) { NativeOwner = owner; return ValueTask.CompletedTask; }
    public ValueTask SetUserAgentAsync(string? userAgent) { UserAgent = userAgent; return ValueTask.CompletedTask; }
    public ValueTask SetBackgroundColorAsync(RgbaColor color) { Background = color; return ValueTask.CompletedTask; }
    public ValueTask ShowPrintDialogAsync(WebViewPrintDialog dialog) { PrintRequests++; return ValueTask.CompletedTask; }
    public Uri? NavigatedTo { get; private set; }
    public IWindowHost Parent { get; private set; } = null!;
    public Action<TestWindow>? ChildCreated { get; init; }
    public TaskCompletionSource ChildCreationStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource? ChildCreationGate { get; set; }
    public TaskCompletionSource? MutationGate { get; set; }
    public TaskCompletionSource MutationQueued { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource MutationFinished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource? ReparentGate { get; set; }
    public TaskCompletionSource ReparentEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Func<Action, ValueTask>? NativeDispatch { get; init; }
    public bool FailNextChild { get; set; }
    public bool CommitChildDocuments { get; set; } = true;
    public LogicalRect Bounds { get; private set; }
    public bool Visible { get; private set; } = true;
    public bool Closed { get; private set; }
    public IWebViewHost WebView => this;
    public ValueTask SetTitleAsync(string title) { Title = title; return ValueTask.CompletedTask; }
    public ValueTask SetBoundsAsync(int width, int height) => ValueTask.CompletedTask;
    public ValueTask ShowAsync() => ValueTask.CompletedTask;
    public ValueTask FocusAsync() => ValueTask.CompletedTask;
    public ValueTask CloseAsync() { Closed = true; Callbacks.Closed(); return ValueTask.CompletedTask; }
    public ValueTask NavigateAsync(Uri destination) { NavigatedTo = destination; return ValueTask.CompletedTask; }
    public ValueTask SetBoundsAsync(LogicalRect bounds) => NativeMutation(() => Bounds = bounds);
    public ValueTask SetVisibleAsync(bool visible) => NativeMutation(() => Visible = visible);
    private async ValueTask NativeMutation(Action mutation)
    {
        try
        {
            if (MutationGate is not { } gate) { mutation(); return; }
            var guard = UiExecutionContext.Capture();
            MutationQueued.TrySetResult();
            await gate.Task.ConfigureAwait(false);
            await NativeDispatch!(() => { guard.Validate(); mutation(); }).ConfigureAwait(false);
        }
        finally { MutationFinished.TrySetResult(); }
    }
    public async ValueTask ReparentAsync(IWindowHost parent, LogicalRect bounds)
    {
        Parent = parent;
        ReparentEntered.TrySetResult();
        if (ReparentGate is { } gate) await gate.Task.ConfigureAwait(false);
    }
    public ValueTask RefreshDocumentAsync()
    {
        if (CommitChildDocuments) Activation = Callbacks.CommitDocument(new Uri("https://netwiv.localhost/index.html"), Guid.NewGuid().ToString("N"));
        return ValueTask.CompletedTask;
    }
    public bool SupportsInitialChildFocus { get; set; } = true;
    public bool LastChildInitiallyFocused { get; private set; }
    public ValueTask<IChildWebViewHost> CreateWebViewAsync(WebViewOptions options, LogicalRect bounds,
        WebViewCallbacks childCallbacks, CancellationToken beforeAdmission = default) =>
        CreateWebViewAsync(options, bounds, childCallbacks, false, beforeAdmission);
    public async ValueTask<IChildWebViewHost> CreateWebViewAsync(WebViewOptions options, LogicalRect bounds,
        WebViewCallbacks childCallbacks, bool initiallyFocused, CancellationToken beforeAdmission = default)
    {
        if (initiallyFocused && !SupportsInitialChildFocus) throw new NotSupportedException("Synthetic initial child focus is unavailable.");
        LastChildInitiallyFocused = initiallyFocused;
        if (FailNextChild) { FailNextChild = false; throw new InvalidOperationException("Synthetic child creation failure."); }
        var child = new TestWindow(childCallbacks, receive) { Parent = this, NativeDispatch = NativeDispatch, CommitChildDocuments = CommitChildDocuments };
        if (CommitChildDocuments) child.Activation = childCallbacks.CommitDocument(new Uri("https://netwiv.localhost/index.html"), Guid.NewGuid().ToString("N"));
        ChildCreated?.Invoke(child);
        if (ChildCreationGate is { } gate) { ChildCreationStarted.TrySetResult(); await gate.Task.ConfigureAwait(false); }
        return child;
    }
    public ValueTask EvaluateAsync(string script) => throw new NotSupportedException();
    public ValueTask EvaluateDocumentAsync(string expectedDocumentNonce, string script) { receive(script); return ValueTask.CompletedTask; }
}

sealed class FakeTray : IInteractiveDesktopTrayIcon
{
    public bool Disposed { get; private set; }
    private int handlers;
    private Action<TrayActivation>? activated;
    public int HandlerCount => Volatile.Read(ref handlers);
    public event Action<TrayActivation>? Activated
    {
        add { activated += value; Interlocked.Increment(ref handlers); }
        remove { activated -= value; Interlocked.Decrement(ref handlers); }
    }
    public void Trigger() => activated?.Invoke(TrayActivation.LeftClick);
    public string Tooltip { get; private set; } = "";
    public MenuRoot? Menu { get; private set; }
    public PixelBuffer? Image { get; private set; }
    public TrayMenuPolicy MenuPolicy { get; private set; }
    public TrayInteractionCapabilities InteractionCapabilities { get; set; } = new(false, false, false, false, false);
    private Action<TrayPointerEvent>? pointer;
    public int PointerHandlers { get; private set; }
    public event Action<TrayPointerEvent>? PointerEvent { add { pointer += value; PointerHandlers++; } remove { pointer -= value; PointerHandlers--; } }
    public void TriggerPointer(TrayPointerEvent value) => pointer?.Invoke(value);
    public void SetMenuPolicy(TrayMenuPolicy policy)
    {
        if (!InteractionCapabilities.ClickMenuPolicy && policy != TrayMenuPolicy.ContextOnly) throw new NotSupportedException();
        MenuPolicy = policy;
    }
    public DesktopMenus Menus { get; set; } = null!;
    public string? RejectMenuText { get; set; }
    private IDisposable? menuReference;
    public void Update(string tooltip, MenuRoot? menu = null)
    {
        if (RejectMenuText is { } rejected && menu is not null && menu.Items.Any(node => node.State.Text == rejected))
            throw new InvalidOperationException("Synthetic native tray menu rejection.");
        var nextReference = menu is null ? null : Menus.Retain(menu);
        menuReference?.Dispose(); menuReference = nextReference;
        Tooltip = tooltip; Menu = menu;
    }
    public void SetVisible(bool visible) { }
    public void SetIcon(PixelBuffer pixels) => Image = pixels;
    public void SetIconFile(string? path) => throw new NotSupportedException();
    public TrayRectangle? Rectangle { get; set; } = new(new(10, 20), new(16, 16));
    public TrayRectangle? GetRectangle() => Rectangle;
    public void Dispose() { Disposed = true; menuReference?.Dispose(); menuReference = null; }
}

sealed class FakeShortcut(Shortcut shortcut, Exception? disposeFailure = null) : IDesktopShortcutRegistration
{
    public Shortcut Shortcut { get; } = shortcut;
    public bool Disposed { get; private set; }
    private Action? activated, released;
    public int HandlerCount { get; private set; }
    public event Action? Activated { add { activated += value; HandlerCount++; } remove { activated -= value; HandlerCount--; } }
    public event Action? Released { add { released += value; HandlerCount++; } remove { released -= value; HandlerCount--; } }
    public void Press() => activated?.Invoke();
    public void Release() => released?.Invoke();
    public void Dispose()
    {
        if (Disposed) return;
        Disposed = true;
        if (disposeFailure is not null) throw disposeFailure;
    }
}

sealed class FakeClipboardSelection
{
    public FakeServices? Owner;
    public string? Html = "<b>synthetic</b>";
}

sealed class FakeServices : IDesktopServices
{
    private readonly bool features;
    private readonly IUiDispatcher dispatcher;
    private readonly FakeClipboardSelection clipboard;
    public FakeServices(IUiDispatcher dispatcher, bool features = false, FakeClipboardSelection? clipboard = null, bool popup = false)
    {
        this.dispatcher = dispatcher;
        Driver = popup ? new FakePopupMenuDriver() : new FakeMenuDriver();
        Menus = new DesktopMenus(dispatcher, Driver); this.features = features;
        Driver.Owner = Menus;
        Tray.Menus = Menus;
        this.clipboard = clipboard ?? new();
        if (features) Tray.InteractionCapabilities = new(true, true, true, true, true);
    }
    public bool Disposed { get; private set; }
    public FakeTray Tray { get; } = new();
    public FakeMenuDriver Driver { get; }
    public bool ShortcutReleaseSupported { get; set; } = true;
    public Exception? CapabilitiesFailure { get; set; }
    public DesktopServiceCapabilities SupportedCapabilities => CapabilitiesFailure is { } failure ? throw failure : new(false, false, true, features, features && ShortcutReleaseSupported, features, features, true, true,
        ClipboardImage: features, Notifications: features, Paths: true, ClipboardClear: true);
    public bool ClipboardCleared { get; private set; }
    public ValueTask ClearClipboardAsync(CancellationToken beforeAdmission = default)
    { ClipboardCleared = true; clipboard.Owner = null; clipboard.Html = null; return ValueTask.CompletedTask; }
    public DesktopMenus Menus { get; }
    public IDesktopTrayIcon CreateTrayIcon(TrayIconOptions options)
    { Tray.Update(options.Tooltip, options.Menu); Tray.SetMenuPolicy(options.MenuPolicy); if (options.Icon is not null) Tray.SetIcon(options.Icon); return Tray; }
    public IReadOnlyList<IDesktopShortcutRegistration> RegisterShortcuts(params Shortcut[] shortcuts) => throw new NotSupportedException();
    public TaskCompletionSource? RegistrationGate { get; init; }
    public Exception? ShortcutDisposeFailure { get; init; }
    public FakeShortcut? RegisteredShortcut { get; private set; }
    public async ValueTask<IReadOnlyList<IDesktopShortcutRegistration>> RegisterShortcutsAsync(IReadOnlyList<Shortcut> shortcuts,
        INativeWindowHandle? parent = null, CancellationToken cancellationToken = default)
    {
        LastParent = parent; RegisteredShortcut = new(shortcuts.Single(), ShortcutDisposeFailure);
        if (RegistrationGate is { } gate) await gate.Task.ConfigureAwait(false);
        return new[] { RegisteredShortcut };
    }
    public string? WrittenText { get; private set; }
    public string? WrittenHtml { get; private set; }
    public PixelBuffer? WrittenImage { get; private set; }
    public ValueTask<string?> ReadClipboardTextAsync(CancellationToken beforeAdmission = default) => ValueTask.FromResult<string?>("synthetic-text");
    public ValueTask<string?> ReadClipboardHtmlAsync(CancellationToken beforeAdmission = default) => ValueTask.FromResult(clipboard.Html);
    public ValueTask<PixelBuffer?> ReadClipboardImageAsync(CancellationToken beforeAdmission = default) =>
        ValueTask.FromResult<PixelBuffer?>(new(1, 1, new byte[] { 1, 2, 3, 255 }));
    public ValueTask WriteClipboardTextAsync(string text, CancellationToken beforeAdmission = default)
    { WrittenText = text; clipboard.Owner = null; clipboard.Html = null; return ValueTask.CompletedTask; }
    public ValueTask WriteClipboardHtmlAsync(string fragment, CancellationToken beforeAdmission = default)
    { WrittenHtml = fragment; clipboard.Owner = this; clipboard.Html = fragment; return ValueTask.CompletedTask; }
    public ValueTask WriteClipboardImageAsync(PixelBuffer image, CancellationToken beforeAdmission = default)
    { WrittenImage = image; clipboard.Owner = null; clipboard.Html = null; return ValueTask.CompletedTask; }
    public FileDialogOptions? LastFileOptions { get; private set; }
    public MessageDialogOptions? LastMessageOptions { get; private set; }
    public INativeWindowHandle? LastParent { get; private set; }
    public string? LastApplicationId { get; private set; }
    public ValueTask<FileDialogResult> ShowFileDialogAsync(FileDialogOptions options, INativeWindowHandle? parent = null, CancellationToken cancellationToken = default)
    {
        LastFileOptions = options; LastParent = parent;
        return ValueTask.FromResult(new FileDialogResult(DialogOutcome.Accepted, new[] { "synthetic/one", "synthetic/two" }));
    }
    public ValueTask<MessageDialogResult> ShowMessageDialogAsync(MessageDialogOptions options, INativeWindowHandle? parent = null, CancellationToken cancellationToken = default)
    {
        LastMessageOptions = options; LastParent = parent;
        return ValueTask.FromResult(options.Buttons is MessageDialogButtons.YesNo or MessageDialogButtons.YesNoCancel ? MessageDialogResult.Yes : MessageDialogResult.Ok);
    }
    public NotificationOptions? LastNotification { get; private set; }
    public int NotificationSubmissionCount { get; private set; }
    private NotificationOptions? pendingNotification;
    public ValueTask<NotificationReceipt> SendNotificationAsync(NotificationOptions notification, CancellationToken beforeAdmission = default)
    { NotificationSubmissionCount++; LastNotification = pendingNotification = notification; return ValueTask.FromResult(new NotificationReceipt("synthetic-notification")); }
    public NotificationForegroundPresentation? DeliverForegroundNotification()
    {
        if (Disposed || pendingNotification is null) return null;
        var presentation = pendingNotification.ForegroundPresentation;
        pendingNotification = null;
        return presentation;
    }
    public PixelBuffer DecodeImage(ReadOnlySpan<byte> encoded) => throw new NotSupportedException();
    public AppDirectories GetDirectories(string applicationId) => throw new NotSupportedException();
    public string GetDirectory(DesktopFolder folder, string? applicationId = null) { LastApplicationId = applicationId; return "synthetic/" + folder; }
    public TaskCompletionSource? DisposalGate { get; init; }
    public Exception? DisposalFailure { get; init; }
    public TaskCompletionSource DisposalStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool AsyncDisposalStarted => DisposalStarted.Task.IsCompleted;
    // Disposed is set before the UI thread clears the menu dictionaries. Readers must wait for teardown.
    private readonly TaskCompletionSource disposalFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task DisposalFinished => disposalFinished.Task;
    public bool AsyncDisposalFinished => DisposalFinished.IsCompleted;
    private Task? disposalCompletion;
    public void Dispose()
    {
        if (Disposed) return;
        Disposed = true; Tray.Dispose(); Menus.Dispose();
        if (ReferenceEquals(clipboard.Owner, this)) { clipboard.Owner = null; clipboard.Html = null; }
    }
    public ValueTask DisposeAsync() => new(disposalCompletion ??= DisposeCoreAsync());
    private async Task DisposeCoreAsync()
    {
        DisposalStarted.TrySetResult();
        try
        {
            if (DisposalGate is { } gate) await gate.Task.ConfigureAwait(false);
            if (dispatcher.CheckAccess()) Dispose();
            else await dispatcher.InvokeSystemAsync(() => { Dispose(); return true; }).ConfigureAwait(false);
            if (DisposalFailure is { } failure) throw failure;
        }
        finally { disposalFinished.TrySetResult(); }
    }
}

class FakeMenuDriver : IMenuDriver, IMenuActionDriver, IApplicationMenuDriver
{
    public HashSet<MenuAction> SupportedActionSet { get; } = [MenuAction.None, MenuAction.Copy, MenuAction.Quit,
        MenuAction.About, MenuAction.Fullscreen, MenuAction.Services, MenuAction.BringAllToFront];
    public IReadOnlySet<MenuAction> SupportedActions => SupportedActionSet;
    public DesktopMenus Owner { get; set; } = null!;
    private IDisposable? aboutReference;
    public AboutMetadata? PresentedAbout { get; private set; }
    public void OpenAbout(MenuSnapshot snapshot, long id)
    {
        CloseAbout();
        aboutReference = Owner.RetainAbout(snapshot, id);
        PresentedAbout = snapshot.Items.Single(entry => entry.Id == id).Options.About;
    }
    public void CloseAbout() { aboutReference?.Dispose(); aboutReference = null; PresentedAbout = null; }
    public Action<long>? Activate { get; set; }
    public Action<nint>? WindowDestroyed { get; set; }
    public IReadOnlyList<MenuAttachmentSnapshot> Attachments { get; private set; } = [];
    public string? RejectText { get; set; }
    public void Replace(IReadOnlyList<MenuAttachmentSnapshot> attachments)
    {
        bool Reject(MenuEntry entry) => entry.Options.Text == RejectText || entry.Children.Any(Reject);
        if (RejectText is not null && attachments.Any(attachment => attachment.Menu.Items.Any(Reject)))
            throw new InvalidOperationException("Synthetic native menu rejection.");
        Attachments = attachments;
    }
    public virtual void Dispose() => CloseAbout();
}

sealed class FakePopupMenuDriver : FakeMenuDriver, IMenuPopupDriver
{
    public MenuSnapshot? Popup { get; private set; }
    private Action? closed;
    public bool PopupClosed { get; private set; }
    public void ShowPopup(MenuSnapshot menu, INativeWindowHandle parent, PhysicalPoint? position, Action completed)
    { Popup = menu; closed = completed; PopupClosed = false; }
    public void ClosePopup() { closed?.Invoke(); closed = null; Popup = null; PopupClosed = true; }
    public override void Dispose() { ClosePopup(); base.Dispose(); }
}
