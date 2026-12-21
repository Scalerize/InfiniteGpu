using System.Text.Json;
using InfiniteGPU.Backend.Features.Finance.Application;
using InfiniteGPU.Backend.Features.Finance.Infrastructure;

namespace InfiniteGPU.Backend.Features.Finance.Handlers;

internal sealed class StripeNotificationHandler(FinanceStore store, ILogger<StripeNotificationHandler> logger)
{
    internal async Task<bool> HandleAsync(string type, JsonElement resource, string? account, CancellationToken ct)
    {
        if (resource.ValueKind != JsonValueKind.Object) return false;
        resource.TryGetProperty("metadata", out var metadata);
        var id = Text(resource, "id");
        var currency = Text(resource, "currency");
        var amount = Integer(resource, "amount");
        var status = Text(resource, "status");
        var marker = Text(metadata, "type");
        var hasOperation = Guid.TryParse(Text(metadata, "settlement_id"), out var settlement);
        switch (type)
        {
            case "payment_intent.succeeded" when marker == "balance_topup":
                if (account is not null || Text(resource, "object") != "payment_intent") return false;
                var legacy = !metadata.TryGetProperty("payment_id", out _);
                var payment = Guid.Empty;
                if (!legacy && (!Guid.TryParse(Text(metadata, "payment_id"), out payment) || payment == Guid.Empty))
                    return false;
                var intent = new CardIntent(id, payment, Text(metadata, "user_id"), amount,
                    Integer(resource, "amount_received"), currency, status, null);
                if (legacy)
                {
                    // The previous API only created a row after synchronous success. An older
                    // 3DS checkout can complete without one, or race a still-running commit.
                    // Never insert a competing row, duplicate a credit or acknowledge the gap.
                    if (await store.HistoricalCardSettledAsync(intent, ct)) return true;
                    logger.LogWarning(new EventId(7224, "LegacyPaymentUnmatched"),
                        "A legacy Stripe receipt needs reconciliation. Returning HTTP 409 without crediting a wallet.");
                    return false;
                }
                return await store.CreditCardAsync(intent, ct) is not null;

            case "charge.refunded":
                if (account is not null || Text(resource, "object") != "charge" || marker != "balance_topup") return true;
                // Older charges carry only the type marker. When present, each extra identifier
                // must agree with the stored payment before a refund can change that account.
                Guid? original = null;
                if (metadata.TryGetProperty("payment_id", out _))
                {
                    if (!Guid.TryParse(Text(metadata, "payment_id"), out var requested)) return false;
                    original = requested;
                }
                var owner = metadata.TryGetProperty("user_id", out _) ? Text(metadata, "user_id") : null;
                return currency == "usd" && await store.RefundCardAsync(Text(resource, "payment_intent"), amount,
                    Integer(resource, "amount_refunded"), original, owner, ct);

            case "transfer.created" or "transfer.reversed" when marker == "provider_settlement":
                if (account is not null || !hasOperation || Text(resource, "object") != "transfer" ||
                    Text(metadata, "manual") is not ("true" or "false")) return false;
                var transfer = new Funding(id, settlement, Text(resource, "destination"), amount, currency,
                    Text(metadata, "manual") == "true", Integer(resource, "amount_reversed"));
                if (type == "transfer.reversed" && transfer.ReversedAmount <= 0) return false;
                return await store.ApplyTransferAsync(transfer, ct) is not null;

            case "payout.paid" or "payout.failed" or "payout.canceled":
                // Automatic bank payouts can combine many transfers. Only match the manual flow.
                if (!hasOperation && !HasFalse(resource, "automatic")) return true;
                if (account is null || Text(resource, "object") != "payout" || type != "payout." + status) return false;
                var transferId = Text(metadata, "transfer_id");
                var payout = new BankPayout(id, account, amount, currency, status, hasOperation ? settlement : null,
                    string.IsNullOrEmpty(transferId) ? null : transferId);
                var result = await store.ApplyPayoutAsync(payout, ct);
                return result is not null || !hasOperation;

            default:
                return true;
        }
    }

    internal static string Text(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var text) &&
        text.ValueKind == JsonValueKind.String ? text.GetString()! : string.Empty;

    private static bool HasFalse(JsonElement value, string name) =>
        value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.False;

    private static long Integer(JsonElement value, string name) =>
        value.TryGetProperty(name, out var number) && number.ValueKind == JsonValueKind.Number &&
        number.TryGetInt64(out var result) ? result : -1;
}
