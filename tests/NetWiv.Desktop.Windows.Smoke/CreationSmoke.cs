using System.Text;
using System.Threading.Channels;
using NetWiv.Desktop;
using NetWiv.Desktop.Bindings;
using NetWiv.Desktop.Windows;

internal static partial class Program
{
    private static void RunCreationScenario()
    {
        var reports = Channel.CreateUnbounded<string>();
        var createdHtml = Signal();
        var childHtml = Signal();
        var resumeCreator = Signal();
        var finishCreator = Signal();
        var binding = new DesktopGuestBindings(new DesktopBindingOptions
        {
            WindowAccess = new Dictionary<string, IReadOnlyCollection<string>>
            { ["creation-main"] = new[] { "creation-created", "creation-destination" } },
            CreationWebView = new WebViewOptions { ResourceHandler = Handle }
        });
        var builder = DesktopApplication.CreateBuilder(new WindowsDesktopBackend());
        binding.Register(builder.Endpoints);
        builder.Lifecycles.Add(binding);
        builder.Endpoints.Add("creation-report", SmokeJson.Default.String, SmokeJson.Default.String, (value, _, _) =>
        { reports.Writer.TryWrite(value); return ValueTask.FromResult(value); });
        builder.Endpoints.Add("creation-resume", SmokeJson.Default.String, SmokeJson.Default.String, async (value, _, token) =>
        { await resumeCreator.Task.WaitAsync(token); return value; });
        builder.Endpoints.Add("creation-finish", SmokeJson.Default.String, SmokeJson.Default.String, async (value, _, token) =>
        { await finishCreator.Task.WaitAsync(token); return value; });
        foreach (string endpoint in new[] { "creation-report", "creation-resume", "creation-finish", "desktop.app.info", "desktop.app.windows",
            "desktop.window.create", "desktop.window.title", "desktop.window.close", "desktop.window.info", "desktop.webview.create", "desktop.webview.list",
            "desktop.webview.info", "desktop.webview.zoom", "desktop.webview.bounds", "desktop.webview.visible", "desktop.webview.reparent", "desktop.webview.close" })
            builder.Permissions.AllowLocal(endpoint);
        using DesktopApplication app = builder.Build();
        app.Run(async session =>
        {
            try
            {
                await session.CreateWindowAsync(new WindowOptions { Id = "creation-destination", Visible = false }, Page("blank.html"));
                await session.CreateWindowAsync(new WindowOptions { Id = "creation-foreign", Visible = false }, Page("blank.html"));
                DesktopWindow creator = await session.CreateWindowAsync(new WindowOptions { Id = "creation-main", Visible = false }, Page("creator.html"));
                await ReadInputReport(reports.Reader, "creation:pre-ready");
                DesktopWindow created = session.GetWindow("creation-created");
                DesktopWebView child = session.GetWebView("creation-child");
                if (!created.DocumentLifetime.IsCancellationRequested || !child.DocumentLifetime.IsCancellationRequested)
                    throw new InvalidOperationException("The before-ready controls did not run before document activation.");
                if (Math.Abs((await created.WebView.GetSnapshotAsync()).ZoomFactor - 1.1) > 0.0001)
                    throw new InvalidOperationException("The selected created-window control did not reach its native view.");
                await ReadInputReport(reports.Reader, "creation:moved-before-ready");
                if (child.Parent.Id != "creation-destination" || Math.Abs((await child.GetSnapshotAsync()).ZoomFactor - 1.3) > 0.0001)
                    throw new InvalidOperationException("The initial-document child move did not commit native control ownership.");
                if (session.TryGetWindow("creation-denied", out _)) throw new InvalidOperationException("Denied guest creation admitted a window.");
                createdHtml.TrySetResult(); childHtml.TrySetResult();
                await ReadEventReports(reports.Reader, ["created:creation-created", "child:creation-destination"]);
                resumeCreator.TrySetResult();
                await ReadInputReport(reports.Reader, "creation:after-reparent");
                if (created.IsClosed || child.IsClosed || child.Parent.Id != creator.Id)
                    throw new InvalidOperationException("Creator navigation destroyed created objects or a committed child move.");
                await child.EvaluateAsync("""
                    void(async()=>{const{connectDesktopClient,defineEndpoint,createDesktopApi}=await import('/netwiv-desktop.js');
                    const client=await connectDesktopClient();const api=createDesktopApi(client);
                    const info=await api.app.info();await client.invoke(defineEndpoint('creation-report'),'child:'+info.windowId);})();
                    """);
                await ReadInputReport(reports.Reader, "child:creation-main");
                finishCreator.TrySetResult();
                await ReadInputReport(reports.Reader, "creation:complete");
                if (!created.IsClosed || !child.IsClosed || session.TryGetWindow("creation-created", out _))
                    throw new InvalidOperationException("Guest object closure did not complete native ownership cleanup.");
            }
            finally
            {
                createdHtml.TrySetResult(); childHtml.TrySetResult(); resumeCreator.TrySetResult(); finishCreator.TrySetResult();
                await session.StopAsync();
            }
        });

        WebViewOptions Page(string path) => new() { LocalPath = path, ResourceHandler = Handle };
        async ValueTask<ResourceResponse> Handle(NetWiv.Desktop.ResourceRequest request, CancellationToken token)
        {
            if (FrontendAssets.TryGetValue(request.Uri.AbsolutePath, out byte[]? module)) return new ResourceResponse(200, "text/javascript", module);
            string body;
            switch (request.Uri.AbsolutePath)
            {
                case "/creator.html": body = CreationStartScript; break;
                case "/creator-after.html": body = CreationAfterScript; break;
                case "/created.html":
                    await createdHtml.Task.WaitAsync(token);
                    body = "const info=await api.app.info();let denied=false;try{await api.window('creation-main').setTitle('forged creator title');}catch{denied=true;}if(!denied)throw'creator authority inherited';await report('created:'+info.windowId);";
                    break;
                case "/child.html":
                    await childHtml.Task.WaitAsync(token);
                    body = "const info=await api.app.info();const own=(await api.webviews()).find(v=>v.webViewId==='creation-child');if(!own||own.windowId!==info.windowId||own.isPrimary)throw'child identity';await report('child:'+info.windowId);";
                    break;
                case "/blank.html": return new ResourceResponse(200, "text/html", Encoding.UTF8.GetBytes("<!doctype html><title>Owned creation destination</title>"));
                default: return new ResourceResponse(404, "text/plain", ReadOnlyMemory<byte>.Empty);
            }
            string html = "<!doctype html><title>Owned guest creation fixture</title><script type=module>"
                + "import {connectDesktopClient,defineEndpoint,createDesktopApi} from '/netwiv-desktop.js';"
                + "const client=await connectDesktopClient(),api=createDesktopApi(client);const report=value=>client.invoke(defineEndpoint('creation-report'),value);"
                + "try{" + body + "}catch(error){await report('FAIL:'+String(error));}</script>";
            return new ResourceResponse(200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(html));
        }
    }

    private const string CreationStartScript = """
        const created=await api.createWindow({windowId:'creation-created',title:'Created guest window',width:240,height:180,visible:false,url:new URL('created.html',location.href).href});
        if(created.windowId!=='creation-created'||created.webViewId!=='creation-created:main')throw'created window identity';
        await api.window(created.windowId).setTitle('Controlled before bridge activation');
        await api.webview({windowId:created.windowId}).setZoom(1.1);
        const child=await api.createWebView({webViewId:'creation-child',bounds:{x:1,y:2,width:210,height:110},url:new URL('child.html',location.href).href});
        if(child.windowId!=='creation-main'||child.isPrimary)throw'created child identity';
        const selected=api.webview({webViewId:child.webViewId});
        await selected.setBounds({x:3.5,y:4.5,width:220.5,height:120.5});await selected.setVisible(false);await selected.setVisible(true);await selected.setZoom(1.2);
        if(Math.abs((await selected.info()).snapshot.zoomFactor-1.2)>0.0001)throw'child selected control';
        let denied=false;try{await api.createWindow({windowId:'creation-denied',visible:false});}catch{denied=true;}if(!denied)throw'window creation grant';
        denied=false;try{await selected.reparent('creation-foreign',{x:0,y:0,width:200,height:100});}catch{denied=true;}if(!denied)throw'destination grant';
        denied=false;try{await api.webview({windowId:'creation-foreign'}).setZoom(1.5);}catch{denied=true;}if(!denied)throw'foreign view selection';
        await report('creation:pre-ready');
        await selected.reparent('creation-destination',{x:5,y:6,width:230,height:130});await selected.setZoom(1.3);
        const moved=(await api.webviews('creation-destination')).find(v=>v.webViewId===child.webViewId);
        if(!moved||moved.windowId!=='creation-destination'||moved.isPrimary)throw'initial child move identity';
        await report('creation:moved-before-ready');await client.invoke(defineEndpoint('creation-resume'),'');
        location.assign(new URL('creator-after.html',location.href));
        """;

    private const string CreationAfterScript = """
        const windows=await api.app.windows();if(!windows.includes('creation-created')||!windows.includes('creation-destination'))throw'creator navigation removed windows';
        const child=(await api.webviews('creation-destination')).find(v=>v.webViewId==='creation-child');if(!child||child.isPrimary)throw'creator navigation removed child';
        const selected=api.webview({webViewId:child.webViewId});if(Math.abs((await selected.info()).snapshot.zoomFactor-1.3)>0.0001)throw'child zoom did not persist';
        await selected.setBounds({x:7,y:8,width:240,height:140});await selected.setVisible(false);await selected.setVisible(true);
        await selected.reparent('creation-main',{x:9,y:10,width:250,height:150});await selected.setZoom(1.4);
        await report('creation:after-reparent');await client.invoke(defineEndpoint('creation-finish'),'');
        await selected.close();if((await api.webviews()).some(v=>v.webViewId==='creation-child'))throw'closed child remained registered';
        await api.window('creation-created').close();if((await api.app.windows()).includes('creation-created'))throw'closed created window remained registered';
        await report('creation:complete');
        """;
}
