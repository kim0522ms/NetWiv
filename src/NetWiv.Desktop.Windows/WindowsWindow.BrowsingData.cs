using System.Runtime.InteropServices;
using NetWiv.Desktop.Windows.Interop;
using NetWiv.Desktop.Windows.WebView2;

namespace NetWiv.Desktop.Windows;

internal sealed partial class WindowsWindow : IWebViewBrowsingDataHost
{
    private IProfile? _profile;
    private IProfile2? _browsingProfile;
    private readonly Dictionary<Task, TaskCompletionSource> _browserOperations = [];
    private bool _waitingForBrowserOperations;

    public BrowsingDataKinds SupportedDataKinds => _browsingProfile is not null ? BrowsingDataKinds.All : BrowsingDataKinds.None;

    private void InitializeBrowsingData()
    {
        if (_webView is not IWebView13 view) return;
        NativeMethods.Check(view.GetProfile(out _profile));
        _browsingProfile = _profile as IProfile2;
    }

    public async ValueTask ClearBrowsingDataAsync(BrowsingDataKinds kinds)
    {
        Task operation = await _backend.Dispatcher.InvokeAsync(() =>
        {
            ThrowIfClosed();
            if (kinds == BrowsingDataKinds.None || (kinds & ~BrowsingDataKinds.All) != 0) throw new ArgumentOutOfRangeException(nameof(kinds));
            if (_browsingProfile is null) throw new NotSupportedException("This WebView2 runtime cannot clear browsing data.");
            uint nativeKinds = ((kinds & BrowsingDataKinds.Cookies) != 0 ? 0x40u : 0)
                | ((kinds & BrowsingDataKinds.Cache) != 0 ? 0x110u : 0)
                | ((kinds & BrowsingDataKinds.LocalStorage) != 0 ? 4u : 0)
                | ((kinds & BrowsingDataKinds.IndexedDb) != 0 ? 2u : 0);
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ClearBrowsingDataCompletedHandler? handler = null;
            handler = new ClearBrowsingDataCompletedHandler(error =>
            {
                _scriptCallbacks.Remove(handler!);
                if (error < 0) completion.TrySetException(Marshal.GetExceptionForHR(error)!); else completion.TrySetResult();
            });
            _scriptCallbacks.Add(handler);
            try { NativeMethods.Check(_browsingProfile.ClearBrowsingData(nativeKinds, handler)); }
            catch { _scriptCallbacks.Remove(handler); throw; }
            _browserOperations.Add(completion.Task, completion);
            _ = RetireBrowserOperationAsync(completion.Task);
            return completion.Task;
        }).ConfigureAwait(false);
        await operation.ConfigureAwait(false);
    }

    private async Task RetireBrowserOperationAsync(Task operation)
    {
        try { await operation; } catch { }
        finally { _browserOperations.Remove(operation); }
    }

    private async Task WaitForBrowserOperationsAsync()
    {
        try { await Task.WhenAll(_browserOperations.Keys).WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (TimeoutException) { FailBrowserOperations(new TimeoutException("WebView2 did not finish clearing browsing data before close.")); }
        catch { }
        finally
        {
            foreach (Task operation in _browserOperations.Keys.Where(operation => operation.IsCompleted).ToArray()) _browserOperations.Remove(operation);
            CompleteDestroy();
        }
    }

    private void FailBrowserOperations(Exception error)
    {
        foreach (TaskCompletionSource operation in _browserOperations.Values) operation.TrySetException(error);
        _browserOperations.Clear();
    }
}
