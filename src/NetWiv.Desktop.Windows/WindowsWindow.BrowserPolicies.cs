using NetWiv.Desktop.Windows.Interop;
using NetWiv.Desktop.Windows.WebView2;

namespace NetWiv.Desktop.Windows;

internal sealed partial class WindowsWindow
{
    private void NavigateInitialWithPolicies(UiExecutionGuard execution)
    {
        execution.Validate();
        ThrowIfClosed();
        var autofill = _webOptions.Context?.GeneralAutofillEnabled;
        var zoom = _webOptions.ZoomHotkeysEnabled;
        if (autofill is null && zoom is null)
        {
            Navigate();
            return;
        }
        NativeMethods.Check(_webView!.GetSettings(out ICoreWebView2Settings? settings));
        try
        {
            var extended = settings as ISettings4;
            if (autofill is not null && extended is null)
                throw new NotSupportedException("This WebView2 runtime cannot control general autofill.");
            int originalAutofill = 0, originalZoom = 0;
            if (autofill is not null) NativeMethods.Check(extended!.GetGeneralAutofillEnabled(out originalAutofill));
            if (zoom is not null) NativeMethods.Check(settings!.GetZoomControlEnabled(out originalZoom));
            bool restoreAutofill = false, restoreZoom = false;
            try
            {
                if (autofill is { } requested && (originalAutofill != 0) != requested)
                {
                    execution.Validate(); ThrowIfClosed();
                    restoreAutofill = true;
                    NativeMethods.Check(extended!.SetGeneralAutofillEnabled(requested ? 1 : 0));
                }
                if (zoom is { } requestedZoom && (originalZoom != 0) != requestedZoom)
                {
                    execution.Validate(); ThrowIfClosed();
                    restoreZoom = true;
                    NativeMethods.Check(settings!.SetZoomControlEnabled(requestedZoom ? 1 : 0));
                }
                // The profile gate remains held until commit/rollback. No native callback
                // or await runs under the process-wide reservation bookkeeping lock.
                Navigate();
            }
            catch (Exception failure)
            {
                var errors = new List<Exception> { failure };
                if (restoreZoom)
                    try { NativeMethods.Check(settings!.SetZoomControlEnabled(originalZoom)); } catch (Exception error) { errors.Add(error); }
                if (restoreAutofill)
                    try
                    {
                        NativeMethods.Check(extended!.SetGeneralAutofillEnabled(originalAutofill));
                        NativeMethods.Check(extended.GetGeneralAutofillEnabled(out int restored));
                        if (restored != originalAutofill)
                            throw new InvalidOperationException("Native general autofill rollback did not restore its live profile setting.");
                    }
                    catch (Exception error) { errors.Add(error); }
                if (errors.Count > 1) throw new AggregateException("Browser policy creation rollback failed.", errors);
                throw;
            }
        }
        finally { Release(settings); }

        void Navigate()
        {
            execution.Validate();
            ThrowIfClosed();
            NativeMethods.Check(_webView!.Navigate((_webOptions.Source ?? new Uri(new Uri("https://netwiv.localhost/"), _webOptions.LocalPath)).AbsoluteUri));
            PresentInitial(execution);
        }
    }

    // Native readback for friend assembly assertions; this never returns profile paths
    // or cached requested values. The caller must own the target's UI turn.
    internal static (bool? GeneralAutofillEnabled, bool ZoomHotkeysEnabled, bool JavaScriptEnabled) ReadBrowserPolicies(IWebViewHost target)
    {
        if (target is not INativeWindowHandle window || !Windows.TryGetValue(window.Handle, out var host))
            throw new ArgumentException("The target is not a live owned Windows WebView.", nameof(target));
        if (!host._backend.Dispatcher.CheckAccess()) throw new InvalidOperationException("Browser policy readback requires its owning UI turn.");
        host.ThrowIfClosed();
        NativeMethods.Check(host._webView!.GetSettings(out ICoreWebView2Settings? settings));
        try
        {
            bool? autofill = null;
            if (settings is ISettings4 extended)
            {
                NativeMethods.Check(extended.GetGeneralAutofillEnabled(out int value));
                autofill = value != 0;
            }
            NativeMethods.Check(settings!.GetZoomControlEnabled(out int zoom));
            NativeMethods.Check(settings.GetScriptEnabled(out int script));
            return (autofill, zoom != 0, script != 0);
        }
        finally { Release(settings); }
    }
}
