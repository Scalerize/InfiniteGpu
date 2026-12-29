using Android.Webkit;
using System.Net;
using System.Text;

namespace InfiniteGPU.Mobile.Bridge;

internal sealed partial class LocalClient
{
    private const string UnavailableQuery = "frontendUnavailable=1";

    private const string RecoverFrontend = """
        (() => {
          const recover = () => {
            const url = new URL(location.href);
            url.searchParams.set("frontendUnavailable", "1");
            location.replace(url.href);
          };
          window.addEventListener("vite:preloadError", event => {
            event.preventDefault();
            recover();
          });
          window.addEventListener("error", event => {
            const resource = event.target;
            if (resource instanceof HTMLScriptElement || resource instanceof HTMLLinkElement) {
              const url = new URL(resource.src || resource.href, location.href);
              if (url.origin === location.origin && /^[/]assets[/].+[.](css|m?js)$/.test(url.pathname)) recover();
            }
          }, true);
        })();
        """;

    private static WebResourceResponse UnavailablePage(string path, string[] query)
    {
        var retryQuery = string.Join('&', query.Where(value => value != UnavailableQuery));
        var retry = WebUtility.HtmlEncode(Origin + path + (retryQuery.Length == 0 ? "" : "?" + retryQuery));
        var html = $$"""
            <!doctype html>
            <html lang="en" class="{{WebAppearance.PreferredClass}}"><head><meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <title>InfiniteGPU</title>
            <style>
            {{WebAppearance.DocumentStyle}}
            body { margin: 0; min-height: 100dvh; display: grid; place-items: center;
              font: 16px system-ui, sans-serif; color: #0f172a; }
            main { box-sizing: border-box; max-width: 24rem; width: 100%; padding: 1.5rem; }
            h1 { font-size: 1.5rem; margin: 0; }
            p { margin: .75rem 0 1.25rem; line-height: 1.5; }
            a { display: inline-block; padding: .65rem 1rem; border-radius: .6rem;
              background: #4338ca; color: white; text-decoration: none; font-weight: 600; }
            a:focus-visible { outline: 2px solid #6366f1; outline-offset: 3px; }
            @media (prefers-color-scheme: dark) { body { color: #f1f5f9; } }
            :root.light body { color: #0f172a; }
            :root.dark body { color: #f1f5f9; }
            </style></head>
            <body><main>
            <h1>InfiniteGPU is unavailable</h1>
            <p>Check your connection, then try again.</p>
            <a href="{{retry}}">Retry</a>
            </main></body></html>
            """;
        var headers = Headers();
        headers["Content-Security-Policy"] = "default-src 'none'; style-src 'unsafe-inline'; frame-ancestors 'none'; base-uri 'none'";
        return new WebResourceResponse("text/html", "UTF-8", 200, "OK", headers,
            new MemoryStream(Encoding.UTF8.GetBytes(html), writable: false));
    }
}
