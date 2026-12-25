using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Finance;
using InfiniteGPU.Backend.Features.Finance.Application;
using InfiniteGPU.Backend.Features.Finance.Commands;
using InfiniteGPU.Backend.Features.Finance.Endpoints;
using InfiniteGPU.Backend.Features.Finance.Handlers;
using InfiniteGPU.Backend.Features.Finance.Infrastructure;
using InfiniteGPU.Backend.Features.Finance.Models;
using InfiniteGPU.Backend.Features.Finance.Queries;
using static InfiniteGPU.DispatchTests.FakeNotification;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private const string Seller = "finance-provider";
    private const string Buyer = "finance-buyer";
    private const string Manual = "finance-legacy";

    internal async Task RunFinanceAsync()
    {
        await SeedAsync();
        await CompletionAsync();
        await FinanceAsync();
    }

    private async Task FinanceAsync()
    {
        FinanceConfiguration();
        await using var db = database.Open();
        var gateway = new FakeGateway();
        var config = new ConfigurationBuilder().AddInMemoryCollection(database.Settings.AsEnumerable())
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Stripe:SecretKey"] = "mock", ["Stripe:WebhookSecret"] = Platform,
                ["Stripe:ConnectWebhookSecret"] = Connected
            }).Build();
        await using var app = await LoopbackHost.StartAsync(database.DbOptions, config, _ct,
            services =>
            {
                services.AddSingleton<TimeProvider>(database.Clock);
                services.AddSingleton<IFinanceGateway>(gateway);
                services.AddFinance(config);
            },
            host =>
            {
                host.MapFinanceEndpoints();
                host.MapStripeWebhookEndpoints();
            });
        Require(ReferenceEquals(gateway, app.Services.GetRequiredService<IFinanceGateway>()));
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = app.BaseAddress };
        using (var anonymous = await http.GetAsync("/api/finance/summary", _ct))
            Require(anonymous.StatusCode == HttpStatusCode.Unauthorized);
        http.DefaultRequestHeaders.Add(LoopbackHost.UserHeader, Buyer);
        await SeedFinanceAsync(db, gateway);
        await WebhookGuardsAsync(http, app.Services);
        await CardTestsAsync(db, http, gateway);
        SetActor(http, Seller);
        await PayoutTestsAsync(db, http, gateway, app.Services);
        SetActor(http, Manual);
        await ManualPayoutTestsAsync(db, http, gateway);
        await CanceledPayoutAsync(db, http, gateway);
        await LegacyPayoutTestsAsync(db, http, gateway, app.Services);
        await StatementTestsAsync(db);
    }

    private static void SetActor(HttpClient http, string actor)
    {
        http.DefaultRequestHeaders.Remove(LoopbackHost.UserHeader);
        http.DefaultRequestHeaders.Add(LoopbackHost.UserHeader, actor);
    }

    private async Task SeedFinanceAsync(AppDbContext db, FakeGateway gateway)
    {
        db.Users.AddRange(
            new Entity.ApplicationUser { Id = Buyer },
            new Entity.ApplicationUser { Id = Seller, Balance = 120m },
            new Entity.ApplicationUser { Id = Manual, Balance = 80m,
                StripeConnectedAccountId = "acct_manual", StripeExternalAccountId = "ba_historical" });
        gateway.Accounts["acct_manual"] = new ConnectedAccount("acct_manual", true, true, "usd");
        var jobs = Jobs(121);
        jobs.Status = TaskState.Completed;
        foreach (var job in jobs.Subtasks)
        {
            var legacy = job.ShardIndex == 120;
            job.Status = SubtaskStatus.Completed;
            job.AssignedProviderId = legacy ? Manual : Seller;
            job.CompletedAt = Now;
            job.Earnings.Add(new Entity.Earning
            {
                ProviderUserId = job.AssignedProviderId,
                Amount = legacy ? 80m : 1m, Status = Entity.EarningStatus.Paid,
                CreatedAtUtc = Now, PaidAtUtc = Now, TaskId = jobs.Id, SubtaskId = job.Id
            });
        }
        db.Tasks.Add(jobs);
        await SaveAsync(db);
    }

    private async Task CardTestsAsync(AppDbContext db, HttpClient http, FakeGateway gateway)
    {
        var id = Guid.NewGuid();
        foreach (var amount in new[] { -30m, 0m, 0.001m, 30.001m, 1_000_000m })
        {
            using var invalid = await http.PostAsJsonAsync("/api/finance/topup", new { requestId = id, amount }, _ct);
            Require(invalid.StatusCode == HttpStatusCode.BadRequest);
        }

        var request = new { requestId = id, amount = 40m };
        using var start = await http.PostAsJsonAsync("/api/finance/topup", request, _ct);
        Require(start.IsSuccessStatusCode && start.Headers.CacheControl?.NoStore == true);
        var init = Present(await start.Content.ReadFromJsonAsync<PaymentReceipt>(_ct));
        Require(init.PaymentId == id && init.Status == "RequiresConfirmation" && init.ClientSecret is not null);
        using var retry = await http.PostAsJsonAsync("/api/finance/topup", request, _ct);
        Require(retry.IsSuccessStatusCode && gateway.Cards.Count == 1);
        using var different = await http.PostAsJsonAsync("/api/finance/topup", new { requestId = id, amount = 90m }, _ct);
        Require(different.StatusCode == HttpStatusCode.Conflict);

        var stripeId = $"pi_{id:N}";
        object Success(long amount, string user = Buyer) => new
        {
            @object = "payment_intent", id = stripeId, currency = "usd", status = "succeeded", amount, amount_received = amount,
            metadata = new { payment_id = id, user_id = user, type = "balance_topup" }
        };
        const string paid = "payment_intent.succeeded";
        Require(await SendAsync(http, paid, Success(4000), _ct, tamper: true) == HttpStatusCode.Unauthorized);
        Require(await SendAsync(http, paid, Success(4000), _ct, live: true) == HttpStatusCode.BadRequest);
        Require(await SendAsync(http, paid, Success(4000), _ct, secret: Connected) == HttpStatusCode.Unauthorized);
        Require(await SendAsync(http, paid, Success(41), _ct) == HttpStatusCode.Conflict);
        Require(await SendAsync(http, paid, Success(4000, Other), _ct) == HttpStatusCode.Conflict);
        Require(await SendAsync(http, paid, Success(4000, Buyer.ToUpperInvariant()), _ct) == HttpStatusCode.Conflict);
        Require(await TestQueries.Balance(db, Buyer, _ct) == 0m);

        SetActor(http, Other);
        using var denied = await http.PostAsync($"/api/finance/topup/{id}/confirm", null, _ct);
        Require(denied.StatusCode == HttpStatusCode.Conflict);
        SetActor(http, Buyer);
        gateway.Cards[stripeId] = gateway.Cards[stripeId] with { Status = "succeeded", Received = 4000 };
        var confirm = http.PostAsync($"/api/finance/topup/{id}/confirm", null, _ct);
        var notify = SendAsync(http, paid, Success(4000), _ct);
        await Task.WhenAll(confirm, notify);
        using var response = await confirm;
        Require(response.IsSuccessStatusCode && await notify == HttpStatusCode.OK);
        Require(await SendAsync(http, paid, Success(4000), _ct) == HttpStatusCode.OK);
        Require(await TestQueries.Balance(db, Buyer, _ct) == 40m);
        using var rejected = await http.PostAsJsonAsync("/api/finance/settlement",
            new { requestId = Guid.NewGuid(), amount = 30m }, _ct);
        Require(rejected.StatusCode == HttpStatusCode.BadRequest && gateway.TransferCount == 0);

        foreach (var (intent, owner, operation) in new[]
        {
            (stripeId + " ", Buyer, id), (stripeId, Seller, id), (stripeId, Buyer, Guid.NewGuid())
        })
        {
            var invalid = new
            {
                @object = "charge", id = "ch_synthetic", payment_intent = intent, currency = "usd",
                amount = 4000, amount_refunded = 1050,
                metadata = new { type = "balance_topup", payment_id = operation, user_id = owner }
            };
            Require(await SendAsync(http, "charge.refunded", invalid, _ct) == HttpStatusCode.Conflict);
            Require(await TestQueries.Balance(db, Buyer, _ct) == 40m);
        }
        foreach (var cumulative in new[] { 1050, 1050, 50, 4000, 4000 })
        {
            var refund = new
            {
                @object = "charge", id = "ch_synthetic", payment_intent = stripeId, currency = "usd",
                amount = 4000, amount_refunded = cumulative, metadata = new { type = "balance_topup" }
            };
            Require(await SendAsync(http, "charge.refunded", refund, _ct) == HttpStatusCode.OK);
            Require(await TestQueries.Balance(db, Buyer, _ct) == (cumulative < 4000 ? 29.50m : 0m));
        }
        Require(await SendAsync(http, paid, Success(4000), _ct) == HttpStatusCode.OK);
        Require(await TestQueries.Balance(db, Buyer, _ct) == 0m);
        Console.WriteLine("OK card capture, owner and signature checks, payment/notification race, out-of-order partial and full refunds.");
    }

    private async Task StatementTestsAsync(AppDbContext db)
    {
        foreach (var size in new[] { 1, 100 })
        {
            var handler = new GetFinanceSummaryQueryHandler(db, database.Clock,
                Options.Create(new FinanceOptions { LedgerPageSize = size, MinimumSettlementUsd = 30, ReplayHours = 12 }), new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider());
            database.Sql.Reset();
            database.Sql.SelectsToSkip = size == 1 ? 0 : 3;
            database.Sql.CaptureNextSelect = true;
            var summary = Present(await handler.Handle(new GetFinanceSummaryQuery(Seller), _ct));
            Require(summary.LedgerEntries.Count == size && summary.LedgerEntries[0].BalanceAfter == summary.Balance);
            var statements = database.Sql.Statements;
            Require(statements.Length == 4 && statements[^1].Contains("UNION ALL", StringComparison.Ordinal));
            Require(statements[^1].Contains("TOP(", StringComparison.Ordinal) &&
                statements[^1].Contains("ORDER BY", StringComparison.Ordinal));
            Require(!statements.Any(q => q.Contains("BankAccountDetails", StringComparison.Ordinal) ||
                q.Contains("StripeExternalAccountId", StringComparison.Ordinal) || q.Contains("PasswordHash", StringComparison.Ordinal)));
            Require(summary.WithdrawableBalance == summary.Balance);
            await database.Sql.InspectPlanAsync(size == 1 ? "Account" : "Ledger", db, _ct);
            if (size == 1)
            {
                var token = Present(summary.NextCursor);
                Require(await handler.NextPage(Requester, token, _ct) is null);
                var older = Present(await handler.NextPage(Seller, token, _ct)).LedgerEntries.Single();
                var first = summary.LedgerEntries.Single();
                Require(older.EntryId != first.EntryId && older.OccurredAtUtc <= first.OccurredAtUtc);
                Require(older.BalanceAfter == first.BalanceAfter +
                    (first.Kind == FinanceLedgerEntryKind.Credit ? -first.Amount : first.Amount));
            }
            if (size == 100)
            {
                var tail = Present(await handler.NextPage(Seller, Present(summary.NextCursor), _ct));
                Require(tail.NextCursor is null && tail.LedgerEntries.Count > 0);
                var all = summary.LedgerEntries.Concat(tail.LedgerEntries).ToArray();
                Require(all.DistinctBy(e => (e.Source, e.EntryId)).Count() == all.Length);
                Require(all.Count(e => e.Title == "Compute earnings") == 120);
                var buyer = Present(await handler.Handle(new GetFinanceSummaryQuery(Requester), _ct));
                Require(buyer.LedgerEntries.Any(entry => entry.Kind == FinanceLedgerEntryKind.Debit &&
                    entry.Amount == 0.00312m && entry.Detail!.EndsWith("$0.0026 × 1.2", StringComparison.Ordinal)));
            }
        }
        Console.WriteLine("OK ledger with 1 or 100 entries, 4 SQL commands including statement totals and 2 payout snapshots.");
    }
}
