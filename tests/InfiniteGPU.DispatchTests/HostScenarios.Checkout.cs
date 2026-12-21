using System.Net;
using System.Net.Http.Json;
using InfiniteGPU.Backend.Features.Finance.Commands;
using Microsoft.AspNetCore.Builder;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private sealed class Gate(int required)
    {
        private int _remaining = required;
        private readonly TaskCompletionSource _blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _continue = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task EnterAsync(CancellationToken ct)
        {
            if (Interlocked.Decrement(ref _remaining) == 0) _blocked.TrySetResult();
            return _continue.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
        }
        internal Task WaitAsync(CancellationToken ct) => _blocked.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        internal void Release() => _continue.TrySetResult();
    }

    private async Task HostCheckoutAsync(WebApplication app, HttpClient http, FakeGateway gateway)
    {
        string buyer = Jwt(app, Buyer);
        string seller = Jwt(app, Seller);
        await using var db = database.Open();
        var cards = new Gate(2);
        gateway.BeforeCard = cards.EnterAsync;
        var id = Guid.NewGuid();
        var request = new { requestId = id, amount = 40m };
        var first = HostRequestAsync(http, TopUp, buyer, request, Browser);
        var second = HostRequestAsync(http, TopUp, buyer, request, Browser);
        try
        {
            await cards.WaitAsync(_ct);
            using var busy = await HostRequestAsync(http, TopUp, seller, request, Browser);
            Require(busy.StatusCode == HttpStatusCode.TooManyRequests);
            Require(await FakeNotification.SendAsync(http, "test.unknown", new { id = "test" }, _ct) == HttpStatusCode.OK);
        }
        finally { cards.Release(); }
        using var a = await first;
        using var b = await second;
        Require(a.StatusCode == HttpStatusCode.OK && b.StatusCode == HttpStatusCode.OK && gateway.Cards.Count == 1);
        var card = Present(await a.Content.ReadFromJsonAsync<PaymentReceipt>(_ct));
        Require(card.Status == "RequiresConfirmation" && card.PaymentId == id && card.ClientSecret != null);
        Require(a.Headers.CacheControl is { NoStore: true, Private: true });
        gateway.BeforeCard = null;

        var pending = new Gate(1);
        gateway.BeforeCard = pending.EnterAsync;
        var sensitive = HostRequestAsync(http, TopUp, buyer, new { requestId = Guid.NewGuid(), amount = 12m }, Browser);
        try
        {
            await pending.WaitAsync(_ct);
            Require(await db.Users.Where(u => u.Id == Buyer).ExecuteUpdateAsync(setters =>
                setters.SetProperty(u => u.SecurityStamp, "buyer-v2"), _ct) == 1);
        }
        finally { pending.Release(); }
        using (var stale = await sensitive)
            Require(stale.StatusCode == HttpStatusCode.Unauthorized && (await stale.Content.ReadAsStringAsync(_ct)).Length == 0);
        using (var stale = await HostRequestAsync(http, "/api/auth/api-key", buyer))
            Require(stale.StatusCode == HttpStatusCode.Unauthorized);
        gateway.BeforeCard = null;

        var checking = new Gate(1);
        gateway.BeforeAccount = checking.EnterAsync;
        var afterReset = HostRequestAsync(http, Payout, seller, new { requestId = Guid.NewGuid(), amount = 100m }, Browser);
        try
        {
            await checking.WaitAsync(_ct);
            Require(await db.Users.Where(u => u.Id == Seller).ExecuteUpdateAsync(setters =>
                setters.SetProperty(u => u.SecurityStamp, "seller-v2"), _ct) == 1);
        }
        finally { checking.Release(); }
        using (var denied = await afterReset)
            Require(denied.StatusCode == HttpStatusCode.Conflict);
        Require(gateway.TransferCount == 0 && await TestQueries.Balance(db, Seller, _ct) == 120m);

        var race = new Gate(2);
        gateway.BeforeAccount = race.EnterAsync;
        seller = Jwt(app, Seller, "seller-v2");
        var attempts = Enumerable.Range(0, 2).Select(_ => HostRequestAsync(http, Payout, seller,
            new { requestId = Guid.NewGuid(), amount = 80m }, Browser)).ToArray();
        try { await race.WaitAsync(_ct); }
        finally { race.Release(); }
        using var outgoing = await attempts[0];
        using var other = await attempts[1];
        Require(new[] { outgoing.StatusCode, other.StatusCode }.Order().SequenceEqual([HttpStatusCode.OK, HttpStatusCode.Conflict]));
        Require(gateway.TransferCount == 1 && await TestQueries.Balance(db, Seller, _ct) == 40m);
        gateway.BeforeAccount = null;
        Console.WriteLine("PASS concurrent checkout and independent webhook limit, reset during Stripe call, two withdrawal reservations, one debit.");

        var firstAccount = Jwt(app, Requester);
        var invalid = new { requestId = Guid.NewGuid(), amount = 0m };
        for (int i = 0; i < 16; ++i)
        {
            using var rejected = await HostRequestAsync(http, TopUp, firstAccount, invalid, Browser);
            Require(rejected.StatusCode == HttpStatusCode.BadRequest);
        }
        using var limited = await HostRequestAsync(http, TopUp, firstAccount, invalid, Browser);
        Require(limited.StatusCode == HttpStatusCode.TooManyRequests && limited.Headers.RetryAfter?.Delta == TimeSpan.FromMinutes(1));
        using var separate = await HostRequestAsync(http, TopUp, Jwt(app, Other), invalid, Browser);
        Require(separate.StatusCode == HttpStatusCode.BadRequest);
        Console.WriteLine("PASS independent financial write limits for two JWT holders behind the same proxy.");
    }
}
