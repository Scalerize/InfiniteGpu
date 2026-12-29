using Android.Content.Res;
using Android.Webkit;
using AndroidX.WebKit;
using InfiniteGPU.ClientBridge;
using Microsoft.Maui.ApplicationModel;
using System.Text;
using System.Text.Json;
using NativeWebView = Android.Webkit.WebView;

namespace InfiniteGPU.Mobile.Bridge;

internal sealed partial class LocalClient(AndroidBridgeSession session, AssetManager assets, Action<bool> loading) :
    WebViewClient, WebViewCompat.IWebMessageListener
{
    internal const string Origin = "https://appassets.androidplatform.net";
    internal const string Channel = "InfiniteGpuHost";
    internal const string ActivityChannel = "InfiniteGpuActivity";
    private static readonly BridgeOrigin LocalOrigin = new(new Uri(Origin));
    private readonly Lock _gate = new();
    private BridgeDocument? _document;
    private MobileAuthFrame? _authFrame;
    private JavaScriptReplyProxy? _reply;
    private bool _closed;
    private bool UsesPublishedFrontend => session.ApiOrigin == ClientEndpoint.DesktopOrigin;

    public override void OnPageStarted(NativeWebView? view, string? url, Android.Graphics.Bitmap? favicon)
    {
        if (IsPage(url)) loading(true);
    }

    public override void OnPageFinished(NativeWebView? view, string? url)
    {
        if (IsPage(url)) loading(false);
    }

    public override bool ShouldOverrideUrlLoading(NativeWebView? view, IWebResourceRequest? request)
    {
        if (request?.Url?.ToString() is not { } address) return true;
        return request.IsForMainFrame ? !IsPage(address) : !AllowsAuthFrame(request, address, navigation: true);
    }

    private bool AllowsAuthFrame(IWebResourceRequest request, string address, bool navigation)
    {
        if (request.IsForMainFrame || session.ApiOrigin == null || session.SignedInLifetime.HasValue) return false;
        MobileAuthFrame? frame;
        lock (_gate) frame = _authFrame;
        return frame?.Allows(request.Method, address, request.IsForMainFrame, navigation, request.RequestHeaders) == true;
    }

    public override WebResourceResponse? ShouldInterceptRequest(NativeWebView? view, IWebResourceRequest? request)
    {
        try
        {
            if (request?.Url?.ToString() is not { } address) return Denied();
            if (session.ApiOrigin is { } api && !request.IsForMainFrame &&
                ClientEndpoint.AllowsWebRequest(api, request.Method, address))
                return null; // The configured API still enforces CORS and authentication.
            if (session.StorageOrigin is { } storage && !request.IsForMainFrame &&
                request.Method is "GET" or "HEAD" or "PUT" or "OPTIONS" &&
                address.StartsWith(storage + "/", StringComparison.Ordinal) &&
                request.RequestHeaders?.Keys.Any(key => key.Equals("Authorization", StringComparison.OrdinalIgnoreCase)) != true)
                return null; // Blob requests use expiring tickets, never an account token.
            if (!address.StartsWith(Origin + "/", StringComparison.Ordinal))
                return AllowsAuthFrame(request, address, navigation: false) ? null : Denied();
            if (request.Method != "GET") return Denied();
            if (request.IsForMainFrame) return IsPage(address) ? Page(new Uri(address)) : Denied();

            // Vite emits flat, content-hashed filenames. Do not expose the rest of the APK.
            const string prefix = Origin + "/assets/";
            if (!address.StartsWith(prefix, StringComparison.Ordinal)) return Denied();
            string name = address[prefix.Length..];
            if (name.Length is < 1 or > 240 || name.Contains("..", StringComparison.Ordinal) ||
                !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')) return Denied();
            var mime = Path.GetExtension(name) switch
            {
                ".js" or ".mjs" => "text/javascript", ".css" => "text/css",
                ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".webp" => "image/webp",
                ".woff2" => "font/woff2", ".svg" => "image/svg+xml",
                _ => null
            };
            if (mime == null) return Denied();
            var content = UsesPublishedFrontend ? PublishedFrontend.Live.AssetAsync(name, mime).GetAwaiter().GetResult()
                : assets.Open("wwwroot/assets/" + name);
            if (content == null) return Denied();
            var headers = Headers();
            if (mime == "text/javascript")
            {
                string destination = name.StartsWith("npy.worker-", StringComparison.Ordinal) &&
                    session.StorageOrigin != null ? session.StorageOrigin : "'none'";
                headers["Content-Security-Policy"] =
                    $"default-src 'none'; script-src 'self'; connect-src {destination}; worker-src 'none'; base-uri 'none'";
            }
            return new WebResourceResponse(mime, mime.StartsWith("text/", StringComparison.Ordinal) ? "UTF-8" : null,
                200, "OK", headers, content);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Local client resource unavailable ({ex.GetType().Name}).");
            return Denied();
        }
    }

    internal bool IsCurrent(string? address, out CancellationToken lifetime)
    {
        lock (_gate)
        {
            lifetime = _document?.Lifetime ?? new CancellationToken(true);
            return !lifetime.IsCancellationRequested && IsPage(address);
        }
    }

    private static bool IsPage(string? address)
    {
        if (address == null || !LocalOrigin.Accepts(new BridgeFrame(address, address, true)) ||
            !Uri.TryCreate(address, UriKind.Absolute, out var uri)) return false;
        if (uri.AbsolutePath is "/" or "/index.html" or "/auth/login" or "/auth/register" or
            "/auth/forgot-password" or "/auth/reset-password" or "/reset-password" or "/tasks" or
            "/requests" or "/studio" or "/api-access" or "/settings" or "/finance") return true;
        var parts = uri.AbsolutePath.Split('/');
        return parts is ["", "studio", var id] && Guid.TryParseExact(id, "D", out _) ||
            parts is ["", "studio", var studio, "conversations", var thread] &&
            Guid.TryParseExact(studio, "D", out _) && Guid.TryParseExact(thread, "D", out _);
    }

    private static Dictionary<string, string> Headers() => new()
    {
        ["Cache-Control"] = "no-store",
        ["X-Content-Type-Options"] = "nosniff",
        ["Referrer-Policy"] = "no-referrer"
    };

    private static WebResourceResponse Denied() =>
        new("text/plain", "UTF-8", 403, "Forbidden", Headers(), new MemoryStream());

    private string ReadPackagedPage()
    {
        using var stream = assets.Open("wwwroot/index.html");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private WebResourceResponse Page(Uri uri)
    {
        var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
        var html = UsesPublishedFrontend
            ? query.Contains(UnavailableQuery) ? null : PublishedFrontend.Live.PageAsync().GetAwaiter().GetResult()
            : ReadPackagedPage();
        if (html != null && !html.Contains("<head>", StringComparison.Ordinal)) return Denied();
        BridgeDocument? previous;
        BridgeDocument? document;
        var authFrame = html == null ? null : new MobileAuthFrame(session.ApiOrigin);
        lock (_gate)
        {
            if (_closed) return Denied();
            _published = published;
            previous = _document;
            _document = document = authFrame == null ? null : new BridgeDocument(LocalOrigin, session.Contract);
            _authFrame = authFrame;
            _reply = null;
        }
        if (previous != null) session.CancelDownload();
        previous?.Dispose();

        if (html == null || document == null || authFrame == null)
            return UnavailablePage(uri.AbsolutePath, query);

        var nonce = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(18));
        var connect = session.ApiOrigin is { } api ? api + " wss://" + new Uri(api).Authority + " " + session.StorageOrigin : "'none'";
        var headers = Headers();
        headers["Content-Security-Policy"] = "default-src 'none'; frame-ancestors 'none'; base-uri 'none'; " +
            $"form-action 'none'; frame-src {authFrame.FrameSource}; object-src 'none'; worker-src {Origin}/assets/; " +
            $"connect-src {connect}; script-src 'self' 'nonce-{nonce}'; " +
            "style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; font-src 'self' data:; media-src 'self' blob:";
        var script = Bootstrap.Replace("__DOCUMENT_ID__", document.DocumentId.ToString("D"), StringComparison.Ordinal)
            .Replace("__API_ORIGIN__", session.ApiOrigin == null ? "null" :
                JsonSerializer.Serialize(session.ApiOrigin, MobileJson.Default.String), StringComparison.Ordinal)
            .Replace("__OFFLINE__", session.Offline ? "true" : "false", StringComparison.Ordinal);
        if (UsesPublishedFrontend) script = RecoverFrontend + script;
        html = html.Replace("<head>", $"<head><style nonce=\"{nonce}\">{WebAppearance.DocumentStyle}</style><script nonce=\"{nonce}\">{script}</script>",
            StringComparison.Ordinal);
        return new WebResourceResponse("text/html", "UTF-8", 200, "OK", headers,
            new MemoryStream(Encoding.UTF8.GetBytes(html), writable: false));
    }

    public async void OnPostMessage(NativeWebView? view, WebMessageCompat? message, Android.Net.Uri? sourceOrigin,
        bool isMainFrame, JavaScriptReplyProxy? replyProxy)
    {
        try
        {
            if (view == null || sourceOrigin == null || message == null || replyProxy == null) return;
            var frame = new BridgeFrame(sourceOrigin.ToString() ?? "", view.Url ?? "", isMainFrame);
            if (!LocalOrigin.Accepts(frame) || !IsPage(frame.DocumentSource) ||
                message.Type != WebMessageCompat.TypeString ||
                message.Data is not { Length: > 0 and <= BridgeContract.MaxMessageBytes } text ||
                Encoding.UTF8.GetByteCount(text) > BridgeContract.MaxMessageBytes) return;

            BridgeDocument? current;
            lock (_gate) current = _document;
            if (current == null) return;
            // The one-way activity port can only invalidate idle time. Never relay text, key codes or a reply.
            if (text.Length == 36 && Guid.TryParseExact(text, "D", out var documentId) && documentId == current.DocumentId)
            {
                session.Interact();
                return;
            }
            var bytes = Encoding.UTF8.GetBytes(text);
            BridgeCall? request = null;
            Outbound reply;
            try
            {
                var response = await current.DispatchAsync(frame, bytes, (call, ct) =>
                {
                    request = call;
                    lock (_gate)
                    {
                        if (current != _document) throw new BridgeException(BridgeError.Disconnected);
                        _reply = replyProxy;
                    }
                    return session.HandleAsync(current, call, ct);
                });
                if (request?.Direction == BridgeDirection.WebEvent)
                {
                    if (request.Name is not ("frontend:ready" or "frontend:requestRuntimeState")) return;
                    reply = new("event", current.DocumentId, null, "desktop:runtimeState", response, null);
                }
                else reply = new("response", current.DocumentId, request?.RequestId, null, response, null);
            }
            catch (BridgeException ex)
            {
                if (ex.Reason is BridgeError.Disconnected or BridgeError.Replay or BridgeError.Origin) return;
                var id = request?.RequestId ?? RejectedRequestId(bytes, current.DocumentId);
                if (id == null) return;
                reply = new("response", current.DocumentId, id, null, null, ex.Reason.ToString());
            }
            Post(current, replyProxy, reply);
        }
        catch (Exception ex)
        {
            // A navigation can detach the Java reply object while a native operation finishes.
            System.Diagnostics.Debug.WriteLine($"WebView message rejected ({ex.GetType().Name}).");
        }
    }

    private static string? RejectedRequestId(byte[] bytes, Guid document)
    {
        using var parsed = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false });
        var root = parsed.RootElement;
        return root.TryGetProperty("documentId", out var value) && value.TryGetGuid(out var id) && id == document &&
            root.TryGetProperty("requestId", out var number) && number.GetString() is { Length: > 0 and <= 16 } text &&
            text.All(char.IsAsciiDigit) ? text : null;
    }

    private void Post(BridgeDocument current, JavaScriptReplyProxy target, Outbound message)
    {
        var encoded = JsonSerializer.Serialize(message, MobileJson.Default.Outbound);
        MainThread.BeginInvokeOnMainThread(() =>
        {
            lock (_gate)
            {
                if (current != _document) return;
            }
            try { target.PostMessage(encoded); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"WebView response dropped ({ex.GetType().Name})."); }
        });
    }

    internal void DownloadProgress(BridgeDocument owner, JsonElement value)
    {
        lock (_gate)
        {
            if (_document != owner || _reply == null) return;
            Post(owner, _reply, new("event", owner.DocumentId, null, "files:progress", value, null));
        }
    }

    internal bool Notify(string eventName, JsonElement? value)
    {
        if (!session.Contract.Allows(eventName, BridgeDirection.NativeEvent)) return false;
        BridgeDocument? current;
        JavaScriptReplyProxy? reply;
        lock (_gate)
        {
            current = _document;
            reply = _reply;
        }
        if (current == null || reply == null) return false;
        Post(current, reply, new("event", current.DocumentId, null, eventName, value, null));
        return true;
    }

    internal void CloseDocument()
    {
        BridgeDocument? previous;
        lock (_gate)
        {
            _closed = true;
            previous = _document;
            _document = null;
            _authFrame = null;
            _reply = null;
        }
        session.CancelDownload();
        previous?.Dispose();
    }
}
