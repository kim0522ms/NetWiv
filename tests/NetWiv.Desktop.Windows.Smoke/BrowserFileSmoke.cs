using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Text;
using System.Text.Json;
using NetWiv.Desktop;
using NetWiv.Desktop.Bindings;
using NetWiv.Desktop.Windows;

internal static partial class Program
{
    private static void RunBrowserFileScenario()
    {
        string path = Path.Combine(Path.GetTempPath(), $"netwiv-{Guid.NewGuid():N}.txt");
        using var fixture = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete,
            4096, FileOptions.DeleteOnClose);
        foreach (bool grant in new[] { false, true })
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var builder = DesktopApplication.CreateBuilder(new WindowsDesktopBackend());
            var bindings = new DesktopGuestBindings(new());
            bindings.Register(builder.Endpoints);
            builder.Lifecycles.Add(bindings);
            builder.Endpoints.Add("ready", SmokeJson.Default.String, SmokeJson.Default.String, (value, _, _) =>
            { ready.TrySetResult(); return ValueTask.FromResult(value); });
            builder.Permissions.AllowLocal("ready");
            if (grant) builder.Permissions.AllowLocal("desktop.webview.getFilePath");
            using var app = builder.Build();
            app.Run(async session =>
            {
                try
                {
                    var window = await session.CreateWindowAsync(new() { Visible = false }, new()
                    {
                        DevTools = true, LocalPath = "index.html",
                        ResourceHandler = (request, _) => ValueTask.FromResult(FrontendAssets.TryGetValue(request.Uri.AbsolutePath, out var module)
                            ? new ResourceResponse(200, "text/javascript", module)
                            : new ResourceResponse(200, "text/html", Encoding.UTF8.GetBytes("""
                                <!doctype html><input type="file" id="fixture"><script type="module">
                                import {connectDesktopClient,defineEndpoint} from '/netwiv-desktop.js';
                                const client=await connectDesktopClient();
                                window.resolveFile=file=>client.getFilePath(file).catch(e=>e.code);
                                await client.invoke(defineEndpoint('ready'),'ready');
                                </script>
                                """)))
                    });
                    await ready.Task.WaitAsync(TimeSpan.FromSeconds(15));
                    var view = window.WebView;
                    var root = await Call("DOM.getDocument", "{}");
                    var node = await Call("DOM.querySelector", $$"""{"nodeId":{{root.GetProperty("root").GetProperty("nodeId")}},"selector":"#fixture"}""");
                    await Call("DOM.setFileInputFiles", $$"""{"nodeId":{{node.GetProperty("nodeId")}},"files":[{{JsonSerializer.Serialize(path, SmokeJson.Default.String)}}]}""");
                    var actual = await view.EvaluateScriptAsync("resolveFile(document.querySelector('#fixture').files[0])").WaitAsync(TimeSpan.FromSeconds(10));
                    if (actual.GetString() != (grant ? path : "permission_denied"))
                        throw new InvalidOperationException("The browser file result or permission check failed.");
                    var synthetic = await view.EvaluateScriptAsync("resolveFile(new File(['x'],'fake.txt'))").WaitAsync(TimeSpan.FromSeconds(10));
                    if (synthetic.GetString() is not ("permission_denied" or "file_path_unavailable"))
                        throw new InvalidOperationException("An unbacked file resolved to a path.");

                    async Task<JsonElement> Call(string method, string json)
                    {
                        var callback = new ProtocolReply();
                        await session.Dispatcher.InvokeAsync(() => callback.Start((WindowsWindow)view.Host, method, json));
                        return await callback.Result.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    }
                }
                finally { await session.StopAsync(); }
            });
        }
        Console.WriteLine("PASS WebView2 file input, explicit grant, denial and unbacked browser file");
    }
}

[GeneratedComInterface, Guid("5C4889F0-5EF6-4C5A-952C-D8F1B92D0574")]
internal partial interface IProtocolReply
{
    [PreserveSig] int Invoke(int error, nint result);
}

[GeneratedComClass]
internal sealed partial class ProtocolReply : IProtocolReply
{
    internal TaskCompletionSource<JsonElement> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal unsafe bool Start(WindowsWindow window, string method, string json)
    {
        var pointer = ComInterfaceMarshaller<IProtocolReply>.ConvertToUnmanaged(this);
        try
        {
            fixed (char* name = method, args = json)
                Marshal.ThrowExceptionForHR(window.CoreWebView.CallDevToolsProtocolMethod((nint)name, (nint)args, (nint)pointer));
        }
        finally { ComInterfaceMarshaller<IProtocolReply>.Free(pointer); }
        return true;
    }

    public int Invoke(int error, nint result)
    {
        try
        {
            Marshal.ThrowExceptionForHR(error);
            using var doc = JsonDocument.Parse(Marshal.PtrToStringUni(result)!);
            Result.TrySetResult(doc.RootElement.Clone());
        }
        catch (Exception failure) { Result.TrySetException(failure); }
        return 0;
    }
}
