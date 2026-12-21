using System.ComponentModel.DataAnnotations;

namespace InfiniteGPU.Backend.Features.Finance;

public sealed class FinanceOptions
{
    [Range(1, 999999)] public int MinimumSettlementUsd { get; set; }
    [Range(1, 250)] public int LedgerPageSize { get; set; }
    [Range(4096, 1_048_576)] public int WebhookMaxBytes { get; set; }
    [Range(1, 120)] public int GatewayTimeoutSeconds { get; set; }
    [Range(1, 23)] public int ReplayHours { get; set; }
    [Range(30, 86400)] public int RecoveryIntervalSeconds { get; set; }
    [Range(1, 50)] public int RecoveryBatchSize { get; set; }
    [Range(1, 128)] public int ConcurrentRequests { get; set; } = 12;
    [Range(1, 32)] public int ConcurrentWebhooks { get; set; } = 8;
    [Range(1, 600)] public int WritesPerMinute { get; set; } = 36;
    [Range(1, 65536)] public int TrackedAccounts { get; set; } = 4096;
    public string? FrontendUrl { get; set; }
}

public sealed class StripeKeys
{
    public string? SecretKey { get; set; }
    public string? WebhookSecret { get; set; }
    public string? ConnectWebhookSecret { get; set; }

    public bool Configured => !string.IsNullOrWhiteSpace(SecretKey) && !string.IsNullOrWhiteSpace(WebhookSecret);
    public bool ConnectConfigured => Configured && !string.IsNullOrWhiteSpace(ConnectWebhookSecret) &&
        !string.Equals(ConnectWebhookSecret, WebhookSecret, StringComparison.Ordinal);
    public bool Live => SecretKey?.StartsWith("sk_live_", StringComparison.Ordinal) == true ||
        SecretKey?.StartsWith("rk_live_", StringComparison.Ordinal) == true;

    // The browser can veto a checkout during a rolling release, never select credentials.
    // An unrecognized server key is not evidence that the server is in test mode.
    internal bool MatchesCheckoutMode(string? mode) =>
        Configured && SecretKey is { Length: > 8 } key && !key.Any(char.IsWhiteSpace) &&
        (mode switch
        {
            "live" => Live,
            "test" => key.StartsWith("sk_test_", StringComparison.Ordinal) ||
                      key.StartsWith("rk_test_", StringComparison.Ordinal),
            _ => false
        });
}
