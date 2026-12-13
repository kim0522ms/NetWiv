using System.Runtime.CompilerServices;

namespace NetWiv.Desktop;

internal interface IDevelopmentAssets
{
    internal static bool Enabled => RuntimeFeature.IsDynamicCodeSupported &&
        AppContext.TryGetSwitch("NetWiv.DevelopmentAssets", out var enabled) && enabled &&
        Environment.GetEnvironmentVariable("NETWIV_DESKTOP_WATCH") == "1";

    void Observe(Func<bool, ValueTask<bool>> refresh, CancellationToken lifetime);
}

public sealed partial class DesktopWebView
{
    internal void ObserveAssets(WebViewOptions options)
    {
        if (!IDevelopmentAssets.Enabled) return;
        var assets = options.DevelopmentAssets ?? options.ResourceHandler?.Target as IDevelopmentAssets;
        assets?.Observe(document.RefreshAssetsAsync, Lifetime);
    }
}

internal sealed partial class DocumentSession
{
    // Only a framework-generated script reaches the currently committed local document.
    // No paths, signal contents or additional guest entry points cross this boundary.
    internal async ValueTask<bool> RefreshAssetsAsync(bool cssOnly)
    {
        string current, nonce, origin;
        lock (gate)
        {
            if (epoch is null || documentNonce is null || source is null ||
                !EndpointPermissions.SameOrigin(source, window.LocalBase)) return false;
            current = epoch;
            nonce = documentNonce;
            origin = SerializedOrigin(source);
        }
        var script = "if(this.__NETWIV_DOCUMENT_NONCE__===" + Quote(nonce) +
            "&&this.__NETWIV_DOCUMENT_ORIGIN__===" + Quote(origin) +
            "&&this.__NETWIV_DESKTOP__?.epoch===" + Quote(current) + "){" +
            (cssOnly ? RefreshStyles : "location.reload();") + "}";
        await window.DeliverAsync(current, nonce, script).ConfigureAwait(false);
        return true;
    }

    // Preserve renderer-owned link nodes and their event handlers. URL.origin
    // can be "null" for distinct custom schemes, so check protocol and host.
    private const string RefreshStyles = """
        (()=>{
          const refresh=()=>{
            for(const link of document.querySelectorAll('link[rel~="stylesheet" i][href]')){
              let url;
              try{url=new URL(link.href);}catch{continue;}
              if(url.protocol!==location.protocol||url.host!==location.host||url.username||url.password)continue;
              url.searchParams.set('_devcss',Date.now().toString());
              link.href=url.href;
            }
          };
          if(document.readyState==='loading')document.addEventListener('DOMContentLoaded',refresh,{once:true});
          else refresh();
        })();
        """;
}
