using System.Linq.Expressions;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Data.Entities;
using InfiniteGPU.Backend.Features.Finance.Domain;
using Microsoft.EntityFrameworkCore;

namespace InfiniteGPU.Backend.Features.Finance.Infrastructure;

internal sealed record Wallet(string UserId, string? Email, string? ConnectedAccountId,
    decimal Balance, decimal TaskHolds, decimal Earnings, decimal Committed, decimal RegionHolds = 0)
{
    internal decimal Reserved => TaskHolds + RegionHolds;
    internal decimal Available => Balance - Reserved;
    internal decimal Withdrawable => FinancePolicy.Withdrawable(Available, Earnings, Committed);
}

internal sealed record CardPayment(Guid Id, string UserId, decimal Amount, decimal Refunded, string IntentId,
    PaymentStatus Status, DateTime CreatedAt);

internal sealed record Outgoing(Guid Id, string UserId, decimal Amount, SettlementStatus Status, string? AccountId,
    string? TransferId, string? PayoutId, DateTime? Reserved, DateTime? Released, bool NeedsReview, DateTime? Updated);

internal static class FinanceQueries
{
    internal static readonly Func<AppDbContext, string, CancellationToken, Task<Wallet?>> WalletByOwner =
        EF.CompileAsyncQuery((AppDbContext db, string owner, CancellationToken ct) =>
            db.Users.TagWith("Finance.Wallet").Where(u => u.Id == owner && u.IsActive)
                .Select(u => new Wallet(u.Id, u.Email, u.StripeConnectedAccountId, u.Balance,
                    db.Tasks.Where(t => t.UserId == u.Id && t.PricingJson != null &&
                        (t.Status == Contracts.Models.TaskStatus.Pending || t.Status == Contracts.Models.TaskStatus.Assigned ||
                         t.Status == Contracts.Models.TaskStatus.InProgress)).Sum(t => t.EstimatedCost),
                    db.Earnings.Where(e => e.ProviderUserId == u.Id && e.Status == EarningStatus.Paid).Sum(e => e.Amount),
                    db.Settlements.Where(s => s.UserId == u.Id && s.Status != SettlementStatus.Failed &&
                        (s.Status != SettlementStatus.Pending || s.ReservedAtUtc != null)).Sum(s => s.Amount),
                    db.RegionSessions.Where(s => s.UserId == u.Id && s.ClosedAtUtc == null && s.ExpiresAtUtc > DateTime.UtcNow)
                        .Sum(s => s.ReservedUsd)))
                .SingleOrDefault());

    private static readonly Expression<Func<Payment, CardPayment>> CardFields =
        p => new CardPayment(p.Id, p.UserId, p.Amount, p.RefundedAmount, p.StripeId, p.Status, p.CreatedAtUtc);

    internal static readonly Func<AppDbContext, Guid, string, CancellationToken, Task<CardPayment?>> PaymentByOwner =
        EF.CompileAsyncQuery((AppDbContext db, Guid id, string user, CancellationToken ct) =>
            db.Payments.Where(p => p.Id == id && p.UserId == user).Select(CardFields).SingleOrDefault());

    internal static readonly Func<AppDbContext, string, CancellationToken, Task<CardPayment?>> ByIntent =
        EF.CompileAsyncQuery((AppDbContext db, string intentId, CancellationToken ct) =>
            db.Payments.Where(p => p.StripeId == intentId).Select(CardFields).SingleOrDefault());

    private static readonly Expression<Func<Settlement, Outgoing>> TransferFields =
        s => new Outgoing(s.Id, s.UserId, s.Amount, s.Status, s.ConnectedAccountId ?? s.User.StripeConnectedAccountId,
            s.FundingTransferId, s.StripeTransferId, s.ReservedAtUtc, s.ReleasedAtUtc, s.FailureReason != null, s.UpdatedAtUtc);

    internal static readonly Func<AppDbContext, Guid, string, CancellationToken, Task<Outgoing?>> ByOwner =
        EF.CompileAsyncQuery((AppDbContext db, Guid id, string user, CancellationToken ct) =>
            db.Settlements.Where(s => s.Id == id && s.UserId == user).Select(TransferFields).SingleOrDefault());

    internal static readonly Func<AppDbContext, Guid, string, CancellationToken, Task<Outgoing?>> ByDestination =
        EF.CompileAsyncQuery((AppDbContext db, Guid id, string accountId, CancellationToken ct) =>
            db.Settlements.Where(s => s.Id == id &&
                (s.ConnectedAccountId ?? s.User.StripeConnectedAccountId) == accountId)
                .Select(TransferFields).SingleOrDefault());

    internal static readonly Func<AppDbContext, string, string, CancellationToken, Task<Outgoing?>> ByPayout =
        EF.CompileAsyncQuery((AppDbContext db, string payoutId, string accountId, CancellationToken ct) =>
            db.Settlements.Where(s => s.StripeTransferId == payoutId &&
                (s.ConnectedAccountId ?? s.User.StripeConnectedAccountId) == accountId)
                .Select(TransferFields).SingleOrDefault());

    internal static readonly Func<AppDbContext, DateTime, DateTime, int, IAsyncEnumerable<Outgoing>> Retryable =
        EF.CompileAsyncQuery((AppDbContext db, DateTime since, DateTime before, int take) =>
            db.Settlements.Where(s => s.ReservedAtUtc >= since && s.ReservedAtUtc < before &&
                 (s.UpdatedAtUtc == null || s.UpdatedAtUtc < before) &&
                 s.ConnectedAccountId != null && s.ConnectedAccountId == s.User.StripeConnectedAccountId &&
                 s.User.IsActive && s.ReleasedAtUtc == null && s.FailureReason == null &&
                 (s.Status == SettlementStatus.Pending && s.FundingTransferId == null ||
                  s.Status == SettlementStatus.Processing && s.FundingTransferId != null && s.StripeTransferId == null))
                .OrderBy(s => s.UpdatedAtUtc ?? s.ReservedAtUtc).ThenBy(s => s.Id)
                .Take(take).Select(TransferFields));
}
