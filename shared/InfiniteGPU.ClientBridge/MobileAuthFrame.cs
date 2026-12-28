namespace InfiniteGPU.ClientBridge;

/// <summary>One instance per local WebView document. The application cannot run third-party scripts.</summary>
public sealed class MobileAuthFrame
{
    internal const string Configuration = "/api/auth/recaptcha";
    private const string Google = "https://www.google.com";
    private const string Static = "https://www.gstatic.com";
    private const string Challenge = "https://recaptcha.google.com";
    private const string Prefix = "/recaptcha/";
    private readonly string? _api;
    private readonly TimeProvider _clock;
    private long _loadedAt = long.MinValue;

    public MobileAuthFrame(string? origin, TimeProvider? clock = null)
    {
        _api = origin is null or ClientEndpoint.DesktopOrigin ? origin :
            ClientEndpoint.Resolve("Isolated", origin)!.OriginalString;
        _clock = clock ?? TimeProvider.System;
    }

    public string FrameSource => _api == null ? "'none'" : _api + Configuration + "/frame";

    /// <summary>
    /// The caller checks ordinary API requests separately. Only the exact cross-origin frame can
    /// start a challenge. Navigation checks alone never open the subresource window.
    /// </summary>
    public bool Allows(string? method, string address, bool mainFrame, bool navigation,
        IEnumerable<KeyValuePair<string, string>>? headers = null)
    {
        if (mainFrame || _api == null || method is not ("GET" or "POST" or "OPTIONS")) return false;
        bool frame = address == FrameSource;
        if (!frame && _api != ClientEndpoint.DesktopOrigin) return false;

        string? destination = null;
        if (headers != null)
        {
            foreach (var (key, value) in headers)
            {
                if (key.Equals("Authorization", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("X-InfiniteGPU-Recaptcha", StringComparison.OrdinalIgnoreCase)) return false;
                if (key.Equals("Sec-Fetch-Dest", StringComparison.OrdinalIgnoreCase)) destination = value;
                if (!frame && key.Equals("Origin", StringComparison.OrdinalIgnoreCase) &&
                    value is not (ClientEndpoint.DesktopOrigin or Google or Challenge)) return false;
            }
        }

        if (frame)
        {
            if (method != "GET" || destination is not (null or "iframe")) return false;
            // Mirrors the lifetime in the React challenge. WebView may intercept on a pool thread.
            if (!navigation) Volatile.Write(ref _loadedAt, _clock.GetTimestamp());
            return true;
        }

        long start = Volatile.Read(ref _loadedAt);
        if (start == long.MinValue || _clock.GetElapsedTime(start) >= TimeSpan.FromSeconds(12)) return false;
        bool google = address.StartsWith(Google + Prefix, StringComparison.Ordinal);
        bool challenge = address.StartsWith(Challenge + Prefix, StringComparison.Ordinal);
        if (!google && !challenge && !address.StartsWith(Static + Prefix, StringComparison.Ordinal)) return false;
        if (navigation || destination is "iframe" or "frame" or "document")
        {
            if (method != "GET" || !google && !challenge) return false;
        }
        else if (!google && method != "GET") return false;

        // Reject path aliases while leaving the challenge's query parameters opaque.
        var path = address.AsSpan();
        int end = path.IndexOfAny('?', '#');
        if (end >= 0) path = path[..end];
        return !path.ContainsAny('%', '\\', ';') && !path.Contains("..", StringComparison.Ordinal) &&
            !path.Contains("/./", StringComparison.Ordinal) && !path.ContainsAnyInRange('\0', ' ');
    }
}
