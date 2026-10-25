// Adapted from the NetWiv-owned archival Windows projection; see src/NetWiv.Platform.Windows.
using System.Runtime.InteropServices.Marshalling;

namespace NetWiv.Desktop.Windows.WebView2;

[GeneratedComClass]
internal sealed partial class EnvironmentCompletedHandler(
    Func<int, ICoreWebView2Environment?, int> callback) : IEnvironmentCompletedHandler
{
    public int Invoke(int errorCode, ICoreWebView2Environment? environment) { using var execution = UiExecutionContext.Suppress(); return callback(errorCode, environment); }
}

[GeneratedComClass]
internal sealed partial class ControllerCompletedHandler(
    Func<int, ICoreWebView2Controller?, int> callback) : IControllerCompletedHandler
{
    public int Invoke(int errorCode, ICoreWebView2Controller? controller) { using var execution = UiExecutionContext.Suppress(); return callback(errorCode, controller); }
}

[GeneratedComClass]
internal sealed partial class AddScriptCompletedHandler(
    Func<int, nint, int> callback) : IAddScriptCompletedHandler
{
    public int Invoke(int errorCode, nint scriptId) { using var execution = UiExecutionContext.Suppress(); return callback(errorCode, scriptId); }
}

[GeneratedComClass]
internal sealed partial class ExecuteScriptCompletedHandler(
    Func<int, nint, int> callback) : IExecuteScriptCompletedHandler
{
    public int Invoke(int errorCode, nint resultJson) { using var execution = UiExecutionContext.Suppress(); return callback(errorCode, resultJson); }
}

[GeneratedComClass]
internal sealed partial class WebMessageReceivedHandler(
    Func<nint, ICoreWebView2WebMessageReceivedEventArgs, int> callback) : IWebMessageReceivedHandler
{
    public int Invoke(nint sender, ICoreWebView2WebMessageReceivedEventArgs args) { using var execution = UiExecutionContext.Suppress(); return callback(sender, args); }
}

[GeneratedComClass]
internal sealed partial class WebResourceRequestedHandler(
    Func<nint, ICoreWebView2WebResourceRequestedEventArgs, int> callback) : IWebResourceRequestedHandler
{
    public int Invoke(nint sender, ICoreWebView2WebResourceRequestedEventArgs args) { using var execution = UiExecutionContext.Suppress(); return callback(sender, args); }
}

[GeneratedComClass]
internal sealed partial class NewBrowserVersionAvailableHandler(Func<nint, nint, int> callback)
    : INewBrowserVersionAvailableHandler
{
    public int Invoke(nint sender, nint args) { using var execution = UiExecutionContext.Suppress(); return callback(sender, args); }
}
