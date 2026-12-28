using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net.Mail;

namespace InfiniteGPU.Backend.Shared.Services;

internal static class EmailAddressPolicy
{
    // One mailbox, never a display name, quoted list, address literal or special-use domain.
    // Syntax is only a first check. Account creation also requires proof of delivery.
    internal static bool TryNormalize(string? value, [NotNullWhen(true)] out string? address)
    {
        address = null;
        if (value is not { Length: > 0 and <= 256 } || value.Any(char.IsControl)) return false;
        var email = value.Trim();
        int at = email.IndexOf('@');
        if (at is < 1 or > 64 || at != email.LastIndexOf('@') || email.Any(char.IsWhiteSpace)) return false;
        var local = email[..at];
        if (local[0] == '.' || local[^1] == '.' || local.Contains("..", StringComparison.Ordinal) ||
            local.Any(c => !char.IsAsciiLetterOrDigit(c) && !"!#$%&'*+-/=?^_`{|}~.".Contains(c))) return false;

        string domain;
        try
        {
            domain = new IdnMapping { UseStd3AsciiRules = true }.GetAscii(email[(at + 1)..]).ToLowerInvariant();
        }
        catch (ArgumentException) { return false; }
        int dot = domain.LastIndexOf('.');
        if (dot < 1 || dot + 2 >= domain.Length || domain[(dot + 1)..].All(char.IsAsciiDigit) ||
            domain.Length + at + 1 > 254 || Uri.CheckHostName(domain) != UriHostNameType.Dns) return false;
        if (domain[(dot + 1)..] is "example" or "invalid" or "localhost" or "test" or "local" or "onion" or "internal" ||
            IsWithin(domain, "example.com") || IsWithin(domain, "example.net") || IsWithin(domain, "example.org") ||
            IsWithin(domain, "home.arpa")) return false;

        var canonical = local + "@" + domain;
        if (!MailAddress.TryCreate(canonical, out var mailbox) || mailbox.Address != canonical) return false;
        address = canonical;
        return true;
    }

    internal static string ForLookup(string value) =>
        TryNormalize(value, out var canonical) ? canonical : value.Trim();

    private static bool IsWithin(string host, string domain) =>
        host == domain || host.EndsWith("." + domain, StringComparison.Ordinal);
}
