using System.Net;
using InfiniteGPU.Backend.Features.Finance;
using InfiniteGPU.Backend.Features.Finance.Application;
using InfiniteGPU.Backend.Features.Finance.Domain;
using InfiniteGPU.Backend.Features.Finance.Handlers;
using InfiniteGPU.Backend.Features.Finance.Infrastructure;
using InfiniteGPU.Backend.Features.Finance.Queries;
using static InfiniteGPU.DispatchTests.FakeNotification;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private void FinanceConfiguration()
    {
        var settings = new ConfigurationBuilder().AddInMemoryCollection(database.Settings.AsEnumerable())
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Stripe:SecretKey"] = "", ["Stripe:WebhookSecret"] = ""
            }).Build();
        using (var provider = new ServiceCollection().AddLogging().AddFinance(settings).BuildServiceProvider())
        {
            Require(!provider.GetRequiredService<IFinanceGateway>().Ready);
            Require(provider.GetRequiredService<IOptions<FinanceOptions>>().Value.MinimumSettlementUsd == 30);
        }

        settings["Finance:ReplayHours"] = "24";
        using var invalid = new ServiceCollection().AddFinance(settings).BuildServiceProvider();
        try
        {
            _ = invalid.GetRequiredService<IOptions<FinanceOptions>>().Value;
            throw new InvalidDataException("A recovery beyond the permitted window was accepted.");
        }
        catch (OptionsValidationException) { }
        Require(FinancePolicy.Withdrawable(50m, 41.7599m, 1m) == 40.75m);
        Require(FinancePolicy.Withdrawable(5m, 900m, 100m) == 5m);
        Require(FinancePolicy.Withdrawable(900m, 5m, 100m) == 0m);
        Require(FinancePolicy.IsOnboardingUrl("https://connect.stripe.com/setup/test"));
        Require(!FinancePolicy.IsOnboardingUrl("https://@connect.stripe.com/setup/test"));
        Require(!FinancePolicy.IsOnboardingUrl("https://connect.stripe.com:1234/setup/test"));
        Require(!new StripeKeys { SecretKey = "mock", WebhookSecret = Platform, ConnectWebhookSecret = Platform }.ConnectConfigured);
    }

    private async Task WebhookGuardsAsync(HttpClient client, IServiceProvider services)
    {
        const string endpoint = "/api/webhooks/stripe";
        var limit = services.GetRequiredService<IOptions<FinanceOptions>>().Value.WebhookMaxBytes;
        // Kestrel stops draining an oversized HTTP/1 request. The connection cannot be reused.
        using (var oversized = new HttpRequestMessage(HttpMethod.Post, endpoint)
            { Content = new ByteArrayContent(new byte[limit + 1]) })
        {
            oversized.Headers.ConnectionClose = true;
            using var response = await client.SendAsync(oversized, _ct);
            Require(response.StatusCode == HttpStatusCode.RequestEntityTooLarge);
        }

        foreach (var signature in new[] { "nonsense", "t=invalid,v1=0000", "t=1,t=3,v1=123", new string('x', 4097) })
        {
            using var invalid = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new StringContent("{}") };
            invalid.Headers.Add("Stripe-Signature", signature);
            using var response = await client.SendAsync(invalid, _ct);
            Require(response.StatusCode == HttpStatusCode.Unauthorized);
        }
        Require(await SendAsync(client, "unknown", new { id = "test" }, _ct, offsetSeconds: -900)
            == HttpStatusCode.Unauthorized);
        Require(await SendAsync(client, "unknown", new { id = "test" }, _ct)
            == HttpStatusCode.OK);
        Console.WriteLine("OK disabled gateway, invalid options, stale signatures, bounded body and malformed headers.");
    }

    private async Task LegacyPayoutTestsAsync(AppDbContext db, HttpClient http, FakeGateway gateway, IServiceProvider services)
    {
        var historical = new Entity.Settlement
        {
            Id = Guid.NewGuid(), Amount = 35m, Status = Entity.SettlementStatus.Processing, UserId = Manual,
            StripeTransferId = "po_historical", CreatedAtUtc = Now.AddDays(-4), BankAccountDetails = "synthetic-legacy-only"
        };
        var uncertain = new Entity.Settlement
        {
            Id = Guid.NewGuid(), Amount = 30m, Status = Entity.SettlementStatus.Pending, UserId = Manual,
            CreatedAtUtc = Now.AddDays(-3), BankAccountDetails = "synthetic-legacy-only"
        };
        db.Settlements.AddRange(historical, uncertain);
        await SaveAsync(db);
        var notice = new
        {
            @object = "payout", id = "po_historical", amount = 3500, currency = "usd", status = "paid",
            automatic = false, metadata = new { }
        };
        Require(await SendAsync(http, "payout.paid", notice, _ct, "acct_wrong") == HttpStatusCode.OK);
        Require((await FinanceQueries.ByOwner(db, historical.Id, Manual, _ct))?.Status == Entity.SettlementStatus.Processing);
        Require(await SendAsync(http, "payout.paid", notice, _ct, "acct_manual") == HttpStatusCode.OK);
        var options = services.GetRequiredService<IOptions<FinanceOptions>>();
        var handler = new GetFinanceSummaryQueryHandler(db, database.Clock, options, new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider());
        var statement = Present(await handler.Handle(new GetFinanceSummaryQuery(Manual), _ct));
        Require(statement.NextPayout is { Amount: 30m, NeedsReview: true });
        Require(statement.PreviousPayout is { Amount: 35m, Status: Entity.SettlementStatus.Completed });
        Require(statement.Balance == 80m && statement.WithdrawableBalance == 45m);
        var transfers = gateway.TransferAttempts;
        await using var scope = services.CreateAsyncScope();
        var recovery = scope.ServiceProvider.GetRequiredService<CreateSettlementCommandHandler>();
        Require(await recovery.ResumeAsync(_ct) == 0 && gateway.TransferAttempts == transfers);
        using var response = await http.GetAsync("/api/finance/summary", _ct);
        var json = await response.Content.ReadAsStringAsync(_ct);
        Require(!json.Contains("synthetic-legacy-only") && !json.Contains("acct_manual") && !json.Contains("ba_historical"));
        Console.WriteLine("OK legacy payment linkage, pending manual reconciliation and statement redaction.");
    }
}
