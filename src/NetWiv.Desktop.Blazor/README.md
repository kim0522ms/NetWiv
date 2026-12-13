# Independent desktop Blazor host

`NetWiv.Desktop.Blazor` connects Microsoft's managed Razor renderer to
`NetWiv.Desktop`. Register services with `AddNetWivDesktopBlazor()`, construct
`BlazorDesktopHost(builder, services)` before `builder.Build()`, and call
`host.CreateWindowAsync(session, windowOptions, blazorOptions)`.

Supply an immutable `AssetBundle` and register explicit root component types:

```csharp
var options = new BlazorWindowOptions(assets);
options.AddRoot<App>("#app");
var window = await host.CreateWindowAsync(session, new WindowOptions(), options);
```

Call `CreateWindowAsync` again with another window ID for a separate window.
To place a Blazor child inside an existing window, create it through the host:

```csharp
var tool = new BlazorWindowOptions(toolAssets) { HostPage = "tool.html" };
tool.AddRoot<Tool>("#app");
var child = await host.CreateWebViewAsync(session, window.Id, "tool", tool,
    new LogicalRect(0, 0, 320, 240));
```

Child IDs are unique within the session and cannot contain a colon. Each view
uses its own asset bundle, root component snapshot, renderer and scoped services.
The host checks that the host page exists before creating a native view.
`_framework/` and `_netwiv/` are reserved for embedded assets. Closing a view
retires its renderer. Reusing its ID creates a fresh scope. All views share the
root service provider, so shared singletons must support concurrent access.
Asset routing does not isolate same-origin browser storage.

The host HTML needs `<base href="/">`, the root element, and
`<script type="module" src="/_netwiv/blazor.js"></script>`. Permit the local base
in the application's CSP (`base-uri 'self'`). The host serves its embedded,
pinned framework and owned IPC scripts; Node, Cargo and an HTTP server are not
needed at runtime. Application asset handling supports extensionless local route
fallback to `HostPage`. Stage Razor class-library assets explicitly. Automatic
discovery of class-library JavaScript initializers is unsupported; the embedded
default initializer manifest is empty.

## Development and Hot Reload

Run `netwiv dev` in a project created with `netwiv init Demo --blazor`.
Managed development uses [dotnet watch](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-watch)
and the existing Microsoft renderer. Supported Razor and C# edits rerender the
current components. Fix a compilation error and save again to continue with
the last working document. An edit that requires a process restart can reset
component state. Use `netwiv dev --no-hot-reload` for rebuilds and restarts.

For local static assets, keep using `AssetBundle.FromDirectory` on
`Path.Combine(AppContext.BaseDirectory, "wwwroot")`. During managed development,
CSS edits update local stylesheet links in place. HTML, JavaScript and other
asset edits reload the document, replacing the renderer and scoped services.
Explicit bundles created with `AssetBundle.FromFiles` stay immutable.

The starter includes `Counter.razor.css`. The Razor SDK applies
[CSS isolation](https://learn.microsoft.com/en-us/aspnet/core/blazor/components/css-isolation)
and the NetWiv desktop SDK stages the generated bundle at
`wwwroot/<AssemblyName>.styles.css` during build and publish. Keep that name
free in the source asset directory. In an existing app, link the bundle from
the host page, for example `<link rel="stylesheet" href="App.styles.css">` for
an assembly named `App`. Saving new rules in an existing component stylesheet
updates the bundle without a document reload. Adding or removing a scoped
stylesheet restarts the host to regenerate the Razor scope attributes.
Referenced Razor class-library assets still require explicit staging.

## Transport and lifetime

Only primary and child WebViews created by the Blazor host may open
`blazor.messages` or call `blazor.receive`. Ordinary child views remain denied.
Both endpoints require explicit local grants installed by this opt-in host.
The host checks the current parent, native view, origin, document epoch and lifetime.
The output stream's first item acknowledges admission before Blazor starts.
Navigation revokes the stream and disposes the old renderer and DI scope;
callbacks cannot complete a new document's calls. Pending JS calls end with a
`JSException` for disconnection through Microsoft's public interop API. Cleanup
has a five-second bound; failures are exposed by `host.Failure` and disposal.
Asynchronous native navigation failures also reach `host.Failure`; cancellation
from a retired document is ignored. A new document can connect while the old
stream's cancellation callbacks are still running.
The caller owns the root service provider. Close windows and dispose the host
before disposing those services. Same-origin application JavaScript remains
trusted, including Blazor's normal `[JSInvokable]` dispatch.

The integration pins Microsoft WebView, Components and JSInterop **8.0.32**.
**NativeAOT and trimmed publishing are unsupported** and package build targets
reject them. The desktop backends' AOT support does not change this boundary.
For source project references, import
`buildTransitive/NetWiv.Desktop.Blazor.targets` explicitly, as the sample does.
Blazor traffic shares the desktop transport limits, including 256 KiB serialized
stream items; it is unsuitable for unbounded render batches or bulk media.

```sh
dotnet run --project tests/NetWiv.Desktop.Blazor.Tests -c Release
dotnet run --project samples/NetWiv.Desktop.BlazorApp -c Release
dotnet run --project samples/NetWiv.Desktop.BlazorApp -c Release -- --smoke
```

Run the development test separately from a desktop test session with Python
3.10+ and the .NET SDK for the selected target. It creates a temporary starter,
opens a real window, edits Razor, C#, ordinary and isolated CSS, recovers from a
Razor compilation error and checks a host-page reload. The assertions compare
the managed instance, document lifetime, bound input, counter and computed CSS.

```sh
python tests/NetWiv.Desktop.Blazor.Tests/hot-reload.py net10.0
```

The focused tests exercise the real managed renderer and modeled transport
admission. The sample smoke performs DOM clicks, input binding, JS interop,
local routing, unregistered child denial, native navigation, window ID reuse
and scoped teardown in the actual platform WebView. It also exercises concurrent
windows, a registered child and child ID reuse. The original single-window
checks were executed with
managed self-contained .NET 8 publishes on Windows x64/WebView2, Linux
x64/WebKitGTK with X11 and native Wayland under WSLg, and macOS arm64/WKWebView.
The Linux smoke asserts the actual GTK display backend. Physical Linux desktop
and minimum-supported macOS acceptance remain separate validation boundaries.

The framework JavaScript is redistributed with its MIT license and third-party
notices. Integration references are Microsoft's
[Blazor Hybrid documentation](https://learn.microsoft.com/en-us/aspnet/core/blazor/hybrid/?view=aspnetcore-8.0),
[WebViewManager](https://github.com/dotnet/aspnetcore/blob/7413d24330774263a78a4f3837ca53493518455a/src/Components/WebView/WebView/src/WebViewManager.cs)
and [WebView IPC](https://github.com/dotnet/aspnetcore/blob/7413d24330774263a78a4f3837ca53493518455a/src/Components/WebView/WebView/src/IpcReceiver.cs)
at the package's source commit. The integration does not copy Microsoft's
renderer implementation.
