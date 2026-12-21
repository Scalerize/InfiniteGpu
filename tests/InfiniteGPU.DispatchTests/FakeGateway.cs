using System.Collections.Concurrent;
using InfiniteGPU.Backend.Features.Finance.Application;

namespace InfiniteGPU.DispatchTests;

internal sealed class FakeGateway : IFinanceGateway
{
    internal enum Outcome { Accepted, Declined, LostResponse }
    public bool Ready { get; set; } = true;
    internal Outcome NextOutcome { get; set; }
    internal int TransferCount => Transfers.Count;
    internal int TransferAttempts;
    internal int PayoutCount => Payouts.Count;
    internal readonly ConcurrentDictionary<string, CardIntent> Cards = new();
    internal readonly ConcurrentDictionary<string, ConnectedAccount> Accounts = new();
    internal readonly ConcurrentDictionary<Guid, Funding> Transfers = new();
    internal readonly ConcurrentDictionary<Guid, BankPayout> Payouts = new();
    internal string? Link { get; set; }
    internal bool Payable { get; set; } = true;
    internal Func<CancellationToken, Task>? BeforeCard { get; set; }
    internal Func<CancellationToken, Task>? BeforeAccount { get; set; }

    public async Task<CardIntent> StartCardAsync(Guid id, string userId, long cents, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (BeforeCard != null) await BeforeCard(ct);
        var key = $"pi_{id:N}";
        return Cards.GetOrAdd(key, _ =>
            new CardIntent(key, id, userId, cents, 0, "usd", "requires_payment_method", $"test_{id:N}"));
    }

    public Task<CardIntent> ReadCardAsync(string stripeId, CancellationToken ct) => Task.FromResult(Cards[stripeId]);

    public Task<ConnectedAccount> OpenAccountAsync(string userId, string country, string? email, CancellationToken ct) =>
        Task.FromResult(Accounts.GetOrAdd($"acct_{userId}", key => new ConnectedAccount(key, false, false, "usd")));

    public async Task<ConnectedAccount> ReadAccountAsync(string id, CancellationToken ct)
    {
        if (BeforeAccount != null) await BeforeAccount(ct);
        return Accounts[id];
    }

    public Task<string> OnboardingAsync(string accountId, Uri returnUri, CancellationToken ct)
    {
        Require(returnUri.AbsolutePath == "/stripe-connect.html");
        return Task.FromResult(Link ?? "https://connect.stripe.com/test-onboarding");
    }

    public Task<Funding> TransferAsync(Guid id, string accountId, long cents, bool manual, CancellationToken ct)
    {
        Interlocked.Increment(ref TransferAttempts);
        var outcome = NextOutcome;
        NextOutcome = Outcome.Accepted;
        if (outcome == Outcome.Declined) throw new GatewayException(true);
        var transfer = Transfers.GetOrAdd(id, _ =>
            new Funding($"tr_{id:N}", id, accountId, cents, "usd", manual, 0));
        if (outcome == Outcome.LostResponse) throw new GatewayException();
        return Task.FromResult(transfer);
    }

    public Task<BankPayout?> PayoutAsync(Guid id, string transferId, string accountId, long cents, CancellationToken ct)
    {
        if (!Payable) return Task.FromResult<BankPayout?>(null);
        return Task.FromResult<BankPayout?>(Payouts.GetOrAdd(id, _ =>
            new BankPayout($"po_{id:N}", accountId, cents, "usd", "pending", id, transferId)));
    }
}
