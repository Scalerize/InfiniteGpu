namespace InfiniteGPU.ClientBridge;

/// <summary>Origins and top-frame status come from the native WebView transport.</summary>
public readonly record struct BridgeFrame(string Source, string DocumentSource, bool IsMainFrame)
{
    public override string ToString() => nameof(BridgeFrame);
}

public sealed class BridgeOrigin
{
    private readonly string _authority;
    private readonly string _explicitHttps;

    public BridgeOrigin(Uri expected, bool allowLoopbackDevelopment = false)
    {
        if (!expected.IsAbsoluteUri || expected.UserInfo.Length != 0 || !expected.IsWellFormedOriginalString() ||
            expected.Host.Length == 0 || expected.Scheme != Uri.UriSchemeHttps && !(allowLoopbackDevelopment &&
                expected.Scheme == Uri.UriSchemeHttp && expected.IsLoopback) ||
            expected.Scheme == Uri.UriSchemeHttps && !expected.IsDefaultPort)
            throw new ArgumentException("Expected a trusted web origin.", nameof(expected));

        _authority = expected.GetLeftPart(UriPartial.Authority);
        _explicitHttps = expected.Scheme == Uri.UriSchemeHttps ? _authority + ":443" : _authority;
        if (!Matches(expected.OriginalString)) throw new ArgumentException("Invalid web authority.", nameof(expected));
    }

    public bool Accepts(BridgeFrame frame) =>
        frame.IsMainFrame && Matches(frame.Source) && Matches(frame.DocumentSource);

    private bool Matches(string? source)
    {
        if (string.IsNullOrEmpty(source) || source.Length > 8192 || source.Contains('\\') ||
            !Uri.TryCreate(source, UriKind.Absolute, out var uri) || uri.UserInfo.Length != 0 ||
            !uri.IsWellFormedOriginalString()) return false;
        return ExactAuthority(source, _authority) || ExactAuthority(source, _explicitHttps);
    }

    private static bool ExactAuthority(string original, string authority) =>
        original.StartsWith(authority, StringComparison.OrdinalIgnoreCase) &&
        (original.Length == authority.Length || original[authority.Length] is '/' or '?' or '#');

    public static Uri? StripeDestination(string? source)
    {
        if (source is not { Length: > 0 and <= 4096 } || source.Contains('\\') ||
            !Uri.TryCreate(source, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps ||
            !url.IsDefaultPort || url.Host != "connect.stripe.com" || url.UserInfo.Length != 0 ||
            !url.IsWellFormedOriginalString()) return null;

        return source.StartsWith("https://connect.stripe.com/", StringComparison.OrdinalIgnoreCase) ||
               source.StartsWith("https://connect.stripe.com:443/", StringComparison.OrdinalIgnoreCase)
            ? url : null;
    }
}
