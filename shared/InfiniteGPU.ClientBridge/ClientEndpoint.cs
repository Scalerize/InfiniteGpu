namespace InfiniteGPU.ClientBridge;

/// <summary>Native build profiles use a single bare HTTPS origin. User input cannot change the active account server.</summary>
public static class ClientEndpoint
{
    public const string DesktopOrigin = "https://api.infinite-gpu.scalerize.fr";

    /// <summary>Limit actions in the mobile WebView. The server independently authorizes every API operation.</summary>
    public static bool AllowsWebRequest(string origin, string? method, string address)
    {
        if (method is not ("GET" or "POST" or "PUT" or "PATCH" or "DELETE" or "HEAD" or "OPTIONS") ||
            !address.StartsWith(origin + "/", StringComparison.Ordinal) ||
            !Uri.TryCreate(address, UriKind.Absolute, out var request) ||
            request.GetLeftPart(UriPartial.Authority) != origin || request.Fragment.Length != 0) return false;
        var path = Uri.UnescapeDataString(request.AbsolutePath);
        if (path.Length > 4096 || path.Contains("//", StringComparison.Ordinal) ||
            path.AsSpan().ContainsAny('\\', '%', ';') || path.Any(char.IsControl) ||
            path.Split('/').Any(s => s is "." or "..")) return false;
        if (path is "/taskhub" or "/taskhub/negotiate") return true;
        if (!path.StartsWith("/api/", StringComparison.Ordinal)) return false;
        // The frame itself must pass MobileAuthFrame, independently of ordinary API reads.
        if (path.StartsWith(MobileAuthFrame.Configuration, StringComparison.OrdinalIgnoreCase))
            return method is "GET" or "OPTIONS" && address == origin + MobileAuthFrame.Configuration;
        if (path.StartsWith("/api/finance", StringComparison.OrdinalIgnoreCase))
            return (method is "GET" or "OPTIONS") && (path is "/api/finance/summary" or "/api/finance/ledger");
        return method is "GET" or "HEAD" or "OPTIONS" || !IsCreationRoute(path[5..]);
    }

    // Keep Studio conversations, edits, quotations, cancellation and result downloads available.
    // Only the standalone submission endpoints carry the optional desktop placement prefix.
    private static bool IsCreationRoute(string relative)
    {
        var route = relative.TrimEnd('/').ToLowerInvariant();
        if (route is "studios" or "request-templates") return true;
        if (route.StartsWith("personal/", StringComparison.Ordinal) || route.StartsWith("mixed/", StringComparison.Ordinal))
            route = route[(route.IndexOf('/') + 1)..];
        return route is "model-runs" or "tasks/create" or "tasks/language" or "tasks/region";
    }

    public static Uri? Resolve(string profile, string? origin) => profile switch
    {
        "Offline" when string.IsNullOrEmpty(origin) => null,
        "Connected" when origin == DesktopOrigin => new(DesktopOrigin),
        "Isolated" when origin != null && IsTestOrigin(origin) => new(origin),
        _ => throw new ArgumentException("Invalid client profile or service origin.", nameof(profile))
    };

    private static bool IsTestOrigin(string value)
    {
        const string prefix = "https://";
        if (!value.StartsWith(prefix, StringComparison.Ordinal) || !value.EndsWith(".test", StringComparison.Ordinal)
            || value.Length > prefix.Length + 253) return false;
        foreach (var label in value[prefix.Length..].Split('.'))
        {
            if (label.Length is < 1 or > 63 || label[0] == '-' || label[^1] == '-' ||
                !label.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-')) return false;
        }
        return true;
    }
}
