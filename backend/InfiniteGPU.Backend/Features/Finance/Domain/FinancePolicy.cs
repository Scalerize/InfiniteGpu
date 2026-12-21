namespace InfiniteGPU.Backend.Features.Finance.Domain;

internal static class FinancePolicy
{
    // Do not truncate arbitrary decimals when converting a dollar amount to the gateway's integer cents.
    public static bool TryCents(decimal amount, out long cents)
    {
        cents = 0;
        if (amount <= 0 || amount > 999_999.99m || decimal.Round(amount, 2) != amount) return false;
        cents = (long)(amount * 100m);
        return true;
    }

    public static decimal Withdrawable(decimal balance, decimal paidEarnings, decimal committed) =>
        decimal.Truncate(Math.Max(0, Math.Min(balance, paidEarnings - committed)) * 100m) / 100m;

    public static bool IsCountry(string? value) =>
        value is { Length: 2 } && char.IsAsciiLetterUpper(value[0]) && char.IsAsciiLetterUpper(value[1]);

    // SQL Server may ignore trailing spaces even under a binary collation.
    public static bool IsGatewayId(string? value, string prefix, int maximum = 256) =>
        value != null && value.Length > prefix.Length && value.Length <= maximum &&
        value.StartsWith(prefix, StringComparison.Ordinal) && !value.AsSpan().ContainsAnyExceptInRange('!', '~');

    public static bool IsOnboardingUrl(string? url) =>
        url is { Length: > 0 and <= 4096 } &&
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == "https" && uri.IsDefaultPort &&
        uri.Host == "connect.stripe.com" && uri.UserInfo.Length == 0 && uri.IsWellFormedOriginalString() &&
        (url.StartsWith("https://connect.stripe.com/", StringComparison.OrdinalIgnoreCase) ||
         url.StartsWith("https://connect.stripe.com:443/", StringComparison.OrdinalIgnoreCase));
}
