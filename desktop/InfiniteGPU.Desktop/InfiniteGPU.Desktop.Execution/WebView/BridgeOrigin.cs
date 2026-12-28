using System;
using System.IO;

namespace InfiniteGPU.Desktop.Services;

internal static class BridgeOrigin
{
    internal static readonly Uri ErrorPage = new(Path.Combine(AppContext.BaseDirectory, "Assets", "ErrorPage.html"));

    internal static bool IsFrontend(string? source, Uri expected) =>
        Uri.TryCreate(source, UriKind.Absolute, out var page) &&
        (expected.Scheme == Uri.UriSchemeHttps && expected.IsDefaultPort ||
         expected.Scheme == Uri.UriSchemeHttp && expected.IsLoopback) &&
        page.Scheme == expected.Scheme && page.UserInfo.Length == 0 && page.IsWellFormedOriginalString() &&
        source.StartsWith(expected.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase) &&
        string.Equals(page.IdnHost, expected.IdnHost, StringComparison.OrdinalIgnoreCase) && page.Port == expected.Port;

    internal static bool IsErrorPage(string? source) =>
        string.Equals(source, ErrorPage.AbsoluteUri, StringComparison.OrdinalIgnoreCase);

    internal static Uri? ResetDestination(Uri source, Uri frontend)
    {
        if (!source.IsAbsoluteUri || source.Scheme != "infinitegpu" || source.Host != "reset-password" ||
            source.UserInfo.Length != 0 || !source.IsDefaultPort || source.AbsolutePath is not ("" or "/") ||
            !source.OriginalString.StartsWith("infinitegpu://reset-password", StringComparison.OrdinalIgnoreCase))
            return null;

        // Existing protocol links carry a query. Only a fragment may reach the embedded browser.
        var target = new UriBuilder(frontend)
        {
            Path = "/reset-password", Query = string.Empty,
            Fragment = source.Query.Length > 1 ? source.Query[1..] : source.Fragment.TrimStart('#')
        };
        return target.Uri;
    }

    internal static Uri? StripeDestination(string? source)
    {
        if (string.IsNullOrWhiteSpace(source) || source.Length > 4096 ||
            !Uri.TryCreate(source, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps ||
            !url.IsDefaultPort || url.Host != "connect.stripe.com" || url.UserInfo.Length != 0 ||
            !url.IsWellFormedOriginalString()) return null;

        // Require an explicit authority boundary. Reject backslash normalization and empty credentials.
        return source.StartsWith("https://connect.stripe.com/", StringComparison.OrdinalIgnoreCase) ||
               source.StartsWith("https://connect.stripe.com:443/", StringComparison.OrdinalIgnoreCase)
            ? url : null;
    }
}
