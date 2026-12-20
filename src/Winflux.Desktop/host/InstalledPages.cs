#if WINFLUX_INSTALLED
using System.IO;
using Microsoft.Web.WebView2.Core;

internal sealed partial class Program
{
    // Keep the existing trusted origin. Only exact embedded asset URLs can return content.
    static void UseInstalledPages(CoreWebView2 core,CoreWebView2Environment env)
    {
        const string prefix="Winflux.Web/";
        var assembly=typeof(Program).Assembly;
        var files=new Dictionary<string,(string Resource,string Type)>(StringComparer.Ordinal);
        foreach(string name in assembly.GetManifestResourceNames())
        {
            string key=name.Replace('\\','/');
            if(!key.StartsWith(prefix,StringComparison.Ordinal))continue;
            string type=Path.GetExtension(key) switch{
                ".html"=>"text/html; charset=utf-8",
                ".js"=>"text/javascript; charset=utf-8",
                ".css"=>"text/css; charset=utf-8",
                ".woff2"=>"font/woff2",
                ".svg"=>"image/svg+xml",
                _=>throw new InvalidDataException("Unexpected desktop content")
            };
            files.Add("https://winflux.test/"+key[prefix.Length..],(name,type));
        }
        if(!files.ContainsKey(PageUrl))throw new InvalidDataException("Missing desktop entry point");
        core.WebResourceRequested+=(_,e)=>{
            if(e.Request.Method!="GET"||!files.TryGetValue(e.Request.Uri,out var file)){
                e.Response=env.CreateWebResourceResponse(null,403,"Local content only","");
                return;
            }
            e.Response=env.CreateWebResourceResponse(assembly.GetManifestResourceStream(file.Resource),200,"OK",
                "Content-Type: "+file.Type+"\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff");
        };
    }
}
#endif
