using System.Net;
using InfiniteGPU.Backend.Features.Finance.Infrastructure;
using static InfiniteGPU.DispatchTests.FakeNotification;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private async Task LegacyStripeAsync(AppDbContext db, HttpClient http, FakeGateway gateway,
        Entity.ApplicationUser user, string current)
    {
        // Old clients used a card token or raw bank instructions, not an idempotency key.
        // Fail closed on those submissions, leaving the ledger and gateway untouched.
        using (var oldTopUp = await HostRequestAsync(http, TopUp, current,
            new { amount = 30, stripePaymentMethodId = "pm_obsolete" }))
            Require(oldTopUp.StatusCode == HttpStatusCode.BadRequest);
        using (var oldPayout = await HostRequestAsync(http, Payout, current,
            new { amount = 30, country = "US", bankAccountDetails = "legacy-placeholder" }))
            Require(oldPayout.StatusCode == HttpStatusCode.BadRequest);
        Require(gateway.Cards.IsEmpty && gateway.TransferAttempts == 0 && gateway.Payouts.IsEmpty);

        const string intent = "pi_legacy_3ds";
        var legacy = new
        {
            @object = "payment_intent", id = intent, currency = "usd", status = "succeeded", amount = 3000,
            amount_received = 3000, metadata = new { type = "balance_topup", user_id = user.Id }
        };
        const string succeeded = "payment_intent.succeeded";
        Require(await SendAsync(http, succeeded, legacy, _ct, live: true) == HttpStatusCode.BadRequest);
        Require(await SendAsync(http, succeeded, legacy, _ct, tamper: true) == HttpStatusCode.Unauthorized);
        Require(await SendAsync(http, succeeded, legacy, _ct, secret: Connected) == HttpStatusCode.Unauthorized);
        Require(await SendAsync(http, succeeded, legacy, _ct) == HttpStatusCode.Conflict);
        Require(await FinanceQueries.ByIntent(db, intent, _ct) == null && await TestQueries.Balance(db, user.Id, _ct) == user.Balance);

        // Model the old synchronous commit arriving *after* a notification. A retry or
        // repeated delayed notification must acknowledge exactly that row without paying again.
        var historical = new Entity.Payment
        {
            UserId = user.Id, Amount = 30m, StripeId = intent, Status = Entity.PaymentStatus.Paid,
            CreatedAtUtc = Now.AddDays(-1), SettledAtUtc = Now.AddDays(-1)
        };
        db.Payments.Add(historical);
        await SaveAsync(db);
        var duplicate = await Task.WhenAll(SendAsync(http, succeeded, legacy, _ct), SendAsync(http, succeeded, legacy, _ct));
        Require(duplicate.All(code => code == HttpStatusCode.OK));
        Require(await SendAsync(http, succeeded, legacy with { amount = 2999, amount_received = 2999 }, _ct) == HttpStatusCode.Conflict);
        Require(await SendAsync(http, succeeded, legacy with { metadata = new { type = "balance_topup", user_id = "other" } }, _ct)
            == HttpStatusCode.Conflict);
        Require(await TestQueries.Balance(db, user.Id, _ct) == user.Balance);

        var withdrawal = new Entity.Settlement
        {
            Id = Guid.NewGuid(), Amount = 35m, Status = Entity.SettlementStatus.Processing, UserId = user.Id,
            StripeTransferId = "po_historical_v1", CreatedAtUtc = Now.AddDays(-1), BankAccountDetails = "legacy-placeholder"
        };
        db.Settlements.Add(withdrawal);
        await SaveAsync(db);
        var payout = new
        {
            @object = "payout", id = withdrawal.StripeTransferId, amount = 3500, currency = "usd", status = "paid",
            automatic = false, metadata = new { user_id = user.Id, settlement_id = withdrawal.Id, transfer_id = "tr_v1" }
        };
        Require(await SendAsync(http, "payout.paid", payout, _ct, user.StripeConnectedAccountId, secret: Platform) == HttpStatusCode.Unauthorized);
        Require(await SendAsync(http, "payout.paid", payout, _ct, user.StripeConnectedAccountId) == HttpStatusCode.OK);
        Require(await SendAsync(http, "payout.paid", payout, _ct, user.StripeConnectedAccountId) == HttpStatusCode.OK);
        Require((await FinanceQueries.ByOwner(db, withdrawal.Id, user.Id, _ct)) is
            { Status: Entity.SettlementStatus.Completed, Reserved: null, Released: null });
        Require(await TestQueries.Balance(db, user.Id, _ct) == user.Balance && gateway.TransferAttempts == 0);
        Console.WriteLine("PASS former Stripe route and signature, test/live and Connect separation, old checkout rejected, " +
            "unlinked 3DS returns 409, delayed commit acknowledged once and old payout reconciled without a balance change.");
    }
}
