using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InfiniteGPU.Backend.Shared.Options;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Auth.Recaptcha;

// Google runs in the API frame. It has neither the application origin nor the native bridge.
// A single message port, supplied by the verified parent, is the only return path.
internal static class RecaptchaFrame
{
    internal static bool ValidOrigins(string[] origins, string host) =>
        origins is { Length: > 0 and <= 64 } && origins.All(value =>
            Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.IsWellFormedOriginalString() &&
            uri.UserInfo.Length == 0 && uri.GetLeftPart(UriPartial.Authority) == value &&
            !value.Contains('*') && (uri.Scheme == "https" || uri.Scheme == "http" && uri.IsLoopback) &&
            (uri.IsLoopback || !string.Equals(uri.Host, host, StringComparison.OrdinalIgnoreCase)));

    internal static Results<ContentHttpResult, NotFound> Get(HttpResponse response, IOptions<RecaptchaOptions> options,
        IOptions<FrontendOptions> frontend)
    {
        var config = options.Value;
        if (!config.Enabled) return TypedResults.NotFound();
        var origins = frontend.Value.AllowedOrigins;
        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(18));
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers.ContentSecurityPolicy =
            "default-src 'none'; base-uri 'none'; form-action 'none'; object-src 'none'; " +
            $"frame-ancestors {string.Join(' ', origins)}; " +
            $"script-src 'nonce-{nonce}' https://www.google.com/recaptcha/ https://www.gstatic.com/recaptcha/; " +
            "frame-src https://www.google.com/recaptcha/ https://recaptcha.google.com/recaptcha/; " +
            "connect-src https://www.google.com/recaptcha/; style-src 'unsafe-inline'; " +
            "img-src data: https://www.gstatic.com/recaptcha/ https://www.google.com/recaptcha/";
        var html = $$"""
            <!doctype html>
            <html lang="en"><head><meta charset="utf-8"><title>Security check</title>
            <style>.grecaptcha-badge { visibility: hidden; }</style></head>
            <body><script nonce="{{nonce}}">
            (() => {
              const trusted = {{JsonSerializer.Serialize(origins)}};
              const host = {{JsonSerializer.Serialize(config.Hostname)}};
              const key = {{JsonSerializer.Serialize(config.SiteKey)}};
              function receive(event) {
                if (window === parent || event.source !== parent || !trusted.includes(event.origin) ||
                    event.origin === location.origin || event.ports.length !== 1) return;
                const action = event.data;
                if (action !== "login" && action !== "register") return;
                removeEventListener("message", receive);
                const port = event.ports[0];
                const send = value => { port.postMessage(value); port.close(); };
                if (location.hostname.toLowerCase() !== host.toLowerCase()) return send(null);
                const script = document.createElement("script");
                script.src = "https://www.google.com/recaptcha/api.js?render=" + encodeURIComponent(key);
                script.async = true;
                script.onerror = () => send(null);
                script.onload = () => {
                  try {
                    grecaptcha.ready(async () => {
                      try { send(await grecaptcha.execute(key, { action })); }
                      catch { send(null); }
                    });
                  } catch { send(null); }
                };
                document.head.appendChild(script);
              }
              addEventListener("message", receive);
            })();
            </script></body></html>
            """;
        return TypedResults.Content(html, "text/html", Encoding.UTF8);
    }
}
