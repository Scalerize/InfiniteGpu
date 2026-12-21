using System.Net;
using System.Net.Http.Json;
using InfiniteGPU.Backend.Features.Finance;
using InfiniteGPU.Backend.Features.Finance.Commands;
using InfiniteGPU.Backend.Features.Finance.Handlers;
using InfiniteGPU.Backend.Features.Finance.Infrastructure;
using static InfiniteGPU.DispatchTests.FakeNotification;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private async Task<SettlementReceipt> WithdrawAsync(HttpClient client, Guid id, decimal amount)
    {
        using var response = await client.PostAsJsonAsync("/api/finance/settlement", new { requestId = id, amount }, _ct);
        Require(response.StatusCode == HttpStatusCode.OK);
        return Present(await response.Content.ReadFromJsonAsync<SettlementReceipt>(_ct));
    }

    private static object TransferNotice(FakeGateway gateway, Guid operation, long reversed = 0)
    {
        var funding = gateway.Transfers[operation];
        return new
        {
            @object = "transfer", id = funding.Id, amount = funding.Amount, currency = "usd",
            destination = funding.AccountId, amount_reversed = reversed,
            metadata = new { type = "provider_settlement", settlement_id = operation, manual = funding.Manual ? "true" : "false" }
        };
    }

    private async Task PayoutTestsAsync(AppDbContext db, HttpClient http, FakeGateway gateway, IServiceProvider services)
    {
        using var legacy = await http.PostAsJsonAsync("/api/finance/settlement", new
        {
            requestId = Guid.NewGuid(), amount = 30m, bankAccountDetails = "synthetic-unsupported-field"
        }, _ct);
        Require(legacy.StatusCode == HttpStatusCode.BadRequest);
        Require((await WithdrawAsync(http, Guid.NewGuid(), 30m)).Status == "NeedsSetup");
        gateway.Link = "https://connect.stripe.com.example.invalid/setup";
        using var malicious = await http.PostAsJsonAsync("/api/finance/connect", new { country = "FR" }, _ct);
        Require(malicious.StatusCode == HttpStatusCode.ServiceUnavailable);
        gateway.Link = null;
        using var setup = await http.PostAsJsonAsync("/api/finance/connect", new { country = "FR" }, _ct);
        Require(setup.StatusCode == HttpStatusCode.OK);
        Require((await setup.Content.ReadFromJsonAsync<PayoutSetup>(_ct)) is { Ready: false, Url: "https://connect.stripe.com/test-onboarding" });
        var account = Present((await FinanceQueries.WalletByOwner(db, Seller, _ct))?.ConnectedAccountId);
        gateway.Accounts[account] = gateway.Accounts[account] with { PaymentsReady = true };
        Require(await TestQueries.Balance(db, Seller, _ct) == 120m);

        var operation = Guid.NewGuid();
        var answers = await Task.WhenAll(WithdrawAsync(http, operation, 40m), WithdrawAsync(http, operation, 40m));
        Require(answers.All(r => r.SettlementId == operation));
        Require((await WithdrawAsync(http, operation, 40m)).Status == "Completed");
        Require(gateway.TransferCount == 1 && gateway.TransferAttempts == 1 && gateway.PayoutCount == 0);
        Require(await TestQueries.Balance(db, Seller, _ct) == 80m);
        var unsolicited = new
        {
            @object = "payout", id = "po_unrelated", amount = 4000, currency = "usd", status = "failed",
            metadata = new { settlement_id = operation, transfer_id = gateway.Transfers[operation].Id }
        };
        Require(await SendAsync(http, "payout.failed", unsolicited, _ct, account) == HttpStatusCode.Conflict);
        Require((await WithdrawAsync(http, operation, 40m)).Status == "Completed");
        Require(await SendAsync(http, "transfer.created", TransferNotice(gateway, operation), _ct) == HttpStatusCode.OK);
        var transfer = gateway.Transfers[operation];
        foreach (var mismatch in new[]
        {
            transfer with { AccountId = transfer.AccountId + " " },
            transfer with { AccountId = "acct_" + transfer.AccountId[5..].ToUpperInvariant() },
            transfer with { Id = transfer.Id + " " }
        })
        {
            gateway.Transfers[operation] = mismatch;
            Require(await SendAsync(http, "transfer.reversed", TransferNotice(gateway, operation, 4000), _ct)
                == HttpStatusCode.Conflict);
            Require(await TestQueries.Balance(db, Seller, _ct) == 80m);
        }
        gateway.Transfers[operation] = transfer;
        Require(await SendAsync(http, "transfer.reversed", TransferNotice(gateway, operation, 4000), _ct) == HttpStatusCode.OK);
        Require(await SendAsync(http, "transfer.reversed", TransferNotice(gateway, operation, 4000), _ct) == HttpStatusCode.OK);
        Require(await SendAsync(http, "transfer.created", TransferNotice(gateway, operation), _ct) == HttpStatusCode.OK);
        Require(await TestQueries.Balance(db, Seller, _ct) == 120m);

        gateway.NextOutcome = FakeGateway.Outcome.Declined;
        var declined = Guid.NewGuid();
        Require((await WithdrawAsync(http, declined, 40m)).Status == "Failed");
        Require((await WithdrawAsync(http, declined, 40m)).Status == "Failed");
        Require(await TestQueries.Balance(db, Seller, _ct) == 120m);

        gateway.NextOutcome = FakeGateway.Outcome.LostResponse;
        var delayed = Guid.NewGuid();
        Require((await WithdrawAsync(http, delayed, 40m)).Status == "Pending");
        Require(await TestQueries.Balance(db, Seller, _ct) == 80m);
        Advance(services.GetRequiredService<IOptions<FinanceOptions>>().Value.RecoveryIntervalSeconds + 1);
        await using (var scope = services.CreateAsyncScope())
        {
            var handler = scope.ServiceProvider.GetRequiredService<CreateSettlementCommandHandler>();
            gateway.NextOutcome = FakeGateway.Outcome.Declined;
            Require(await handler.ResumeAsync(_ct) == 1);
            Require(await TestQueries.Balance(db, Seller, _ct) == 80m);
            Require((await WithdrawAsync(http, delayed, 40m)).Status == "Pending");
            Advance(services.GetRequiredService<IOptions<FinanceOptions>>().Value.RecoveryIntervalSeconds + 1);
            Require(await handler.ResumeAsync(_ct) == 1);
        }
        Require((await WithdrawAsync(http, delayed, 40m)).Status == "Completed");
        Require(gateway.TransferCount == 2 && gateway.PayoutCount == 0);
        Require(await TestQueries.Balance(db, Seller, _ct) == 80m);

        var requests = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var race = await Task.WhenAll(requests.Select(requestId =>
            http.PostAsJsonAsync("/api/finance/settlement", new { requestId, amount = 50m }, _ct)));
        try
        {
            Require(race.Count(r => r.IsSuccessStatusCode) == 1);
            Require(await TestQueries.Balance(db, Seller, _ct) == 30m);
            Require(gateway.TransferCount == 3 && gateway.PayoutCount == 0);
        }
        finally { foreach (var response in race) response.Dispose(); }
        Console.WriteLine("OK hosted setup, no bank data, withdrawal concurrency, idempotent transfer, recovery and release.");
    }

    private async Task ManualPayoutTestsAsync(AppDbContext db, HttpClient http, FakeGateway gateway)
    {
        var operation = Guid.NewGuid();
        var outcome = await WithdrawAsync(http, operation, 40m);
        Require(outcome.Status == "Processing" && gateway.PayoutCount == 1);
        var payout = gateway.Payouts[operation];
        object Resource(string status) => new
        {
            @object = "payout", id = payout.Id, amount = 4000, currency = "usd", status,
            automatic = false, metadata = new { settlement_id = operation, transfer_id = payout.TransferId }
        };
        Require(await SendAsync(http, "payout.paid", Resource("paid"), _ct, "acct_wrong") == HttpStatusCode.Conflict);
        Require(await SendAsync(http, "payout.paid", Resource("paid"), _ct,
            payout.AccountId, secret: Platform) == HttpStatusCode.Unauthorized);
        Require(await SendAsync(http, "payout.failed", Resource("failed"), _ct, payout.AccountId) == HttpStatusCode.OK);
        Require(await SendAsync(http, "payout.failed", Resource("failed"), _ct, payout.AccountId) == HttpStatusCode.OK);
        Require(await SendAsync(http, "payout.paid", Resource("paid"), _ct, payout.AccountId) == HttpStatusCode.OK);
        Require(await TestQueries.Balance(db, Manual, _ct) == 40m);
        Require((await WithdrawAsync(http, operation, 40m)).Status == "Review");
        Require(await SendAsync(http, "transfer.reversed", TransferNotice(gateway, operation, 4000), _ct) == HttpStatusCode.OK);
        Require(await TestQueries.Balance(db, Manual, _ct) == 80m);
        Require((await WithdrawAsync(http, operation, 40m)).Status == "Failed");
        Require(gateway.PayoutCount == 1);
        Console.WriteLine("OK legacy account, separate Connect signature, failed payout and confirmed reversal. No live Stripe calls.");
    }

    private async Task CanceledPayoutAsync(AppDbContext db, HttpClient http, FakeGateway gateway)
    {
        var operation = Guid.NewGuid();
        var attempts = gateway.TransferAttempts;
        var payouts = gateway.PayoutCount;
        Require((await WithdrawAsync(http, operation, 40m)).Status == "Processing");
        var payout = gateway.Payouts[operation];
        var notice = new
        {
            @object = "payout", id = payout.Id, amount = 4000, currency = "usd", status = "canceled",
            automatic = false, metadata = new { settlement_id = operation, transfer_id = payout.TransferId }
        };
        var cancellation = Guid.NewGuid();
        var reversal = Guid.NewGuid();
        Task<HttpStatusCode> CancelAsync() =>
            SendAsync(http, "payout.canceled", notice, _ct, payout.AccountId, eventId: cancellation);
        Task<HttpStatusCode> ReverseAsync() =>
            SendAsync(http, "transfer.reversed", TransferNotice(gateway, operation, 4000), _ct, eventId: reversal);

        Require(await SendAsync(http, "payout.canceled", notice, _ct, payout.AccountId, secret: Platform)
            == HttpStatusCode.Unauthorized);
        Require(await SendAsync(http, "payout.canceled", notice, _ct, payout.AccountId, tamper: true)
            == HttpStatusCode.Unauthorized);
        Require(await SendAsync(http, "payout.canceled", notice, _ct, "acct_wrong") == HttpStatusCode.Conflict);
        Require(await FinanceQueries.ByOwner(db, operation, Manual, _ct) is
            { Status: Entity.SettlementStatus.Processing, NeedsReview: false, Released: null });

        // A canceled bank payout does not reverse the transfer to the connected account.
        Require(await CancelAsync() == HttpStatusCode.OK);
        Require(await CancelAsync() == HttpStatusCode.OK);
        Require((await WithdrawAsync(http, operation, 40m)).Status == "Review");
        Require(await FinanceQueries.ByOwner(db, operation, Manual, _ct) is
            { Status: Entity.SettlementStatus.Processing, NeedsReview: true, Reserved: not null, Released: null });
        Require(await FinanceQueries.WalletByOwner(db, Manual, _ct) is { Balance: 40m, Committed: 40m });

        Require(await ReverseAsync() == HttpStatusCode.OK);
        var released = Present(await FinanceQueries.ByOwner(db, operation, Manual, _ct));
        Require(released is { Status: Entity.SettlementStatus.Failed, Released: not null });
        Require(await FinanceQueries.WalletByOwner(db, Manual, _ct) is { Balance: 80m, Committed: 0m });
        Advance(1);
        Require(await CancelAsync() == HttpStatusCode.OK);
        Require(await ReverseAsync() == HttpStatusCode.OK);
        Require(await FinanceQueries.ByOwner(db, operation, Manual, _ct) == released);
        Require(await FinanceQueries.WalletByOwner(db, Manual, _ct) is { Balance: 80m, Committed: 0m });
        Require(gateway.TransferAttempts == attempts + 1 && gateway.PayoutCount == payouts + 1);
        Console.WriteLine("OK signed Connect payout.canceled, review until full reversal and no duplicate release on replay.");
    }
}
