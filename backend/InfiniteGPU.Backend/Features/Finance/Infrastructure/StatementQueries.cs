using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace InfiniteGPU.Backend.Features.Finance.Infrastructure;

internal sealed record Totals(decimal Balance, string? Country, bool Connected,
    decimal Earned, decimal PaidIn, decimal Spent, decimal Committed,
    decimal EarnedToday, decimal PaidInToday, decimal SpentToday, decimal CommittedToday, decimal Pending,
    decimal TaskHolds, decimal RegionHolds = 0)
{
    internal decimal Reserved => TaskHolds + RegionHolds;
}

internal sealed record Snapshot(Guid Id, decimal Amount, DateTime CreatedAt, DateTime? CompletedAt,
    SettlementStatus Status, bool Review);

internal sealed record LedgerLine(Guid Id, decimal Amount, DateTime Occurred, int Source, Guid? TaskId, int Status,
    decimal? ProviderCost);

internal static class StatementQueries
{
    // Keep SUMs separate until the domain calculation. SQL Server can reduce the scale when adding
    // decimal(38,6) sums, which can lose micro-dollar credits in busy accounts.
    internal static readonly Func<AppDbContext, string, DateTime, CancellationToken, Task<Totals?>> Account =
        EF.CompileAsyncQuery((AppDbContext db, string user, DateTime since, CancellationToken ct) =>
            db.Users.Where(u => u.Id == user && u.IsActive)
                .Select(u => new Totals(u.Balance, u.Country,
                    u.StripeConnectedAccountId != null && u.StripeConnectedAccountId != "",
                    db.Earnings.Where(e => e.ProviderUserId == u.Id && e.Status == EarningStatus.Paid).Sum(e => e.Amount),
                    db.Payments.Where(p => p.UserId == u.Id && p.Status == PaymentStatus.Paid).Sum(p => p.Amount - p.RefundedAmount),
                    db.Withdrawals.Where(w => w.RequestorUserId == u.Id && w.Status == WithdrawalStatus.Settled).Sum(w => w.Amount),
                    db.Settlements.Where(s => s.UserId == u.Id && s.Status != SettlementStatus.Failed &&
                        (s.Status != SettlementStatus.Pending || s.ReservedAtUtc != null)).Sum(s => s.Amount),
                    db.Earnings.Where(e => e.ProviderUserId == u.Id && e.Status == EarningStatus.Paid &&
                        (e.PaidAtUtc ?? e.CreatedAtUtc) >= since).Sum(e => e.Amount),
                    db.Payments.Where(p => p.UserId == u.Id && p.Status == PaymentStatus.Paid &&
                        (p.SettledAtUtc ?? p.CreatedAtUtc) >= since).Sum(p => p.Amount - p.RefundedAmount),
                    db.Withdrawals.Where(w => w.RequestorUserId == u.Id && w.Status == WithdrawalStatus.Settled &&
                        (w.SettledAtUtc ?? w.CreatedAtUtc) >= since).Sum(w => w.Amount),
                    db.Settlements.Where(s => s.UserId == u.Id && s.Status != SettlementStatus.Failed &&
                        (s.Status != SettlementStatus.Pending || s.ReservedAtUtc != null) &&
                        s.CreatedAtUtc >= since).Sum(s => s.Amount),
                    db.Earnings.Where(e => e.ProviderUserId == u.Id && e.Status == EarningStatus.Pending).Sum(e => e.Amount),
                    db.Tasks.Where(t => t.UserId == u.Id && t.PricingJson != null &&
                        (t.Status == Contracts.Models.TaskStatus.Pending || t.Status == Contracts.Models.TaskStatus.Assigned ||
                         t.Status == Contracts.Models.TaskStatus.InProgress)).Sum(t => t.EstimatedCost),
                    db.RegionSessions.Where(s => s.UserId == u.Id && s.ClosedAtUtc == null && s.ExpiresAtUtc > DateTime.UtcNow)
                        .Sum(s => s.ReservedUsd)))
                .SingleOrDefault());

    internal static readonly Func<AppDbContext, string, DateTime, CancellationToken, Task<Snapshot?>> Next =
        EF.CompileAsyncQuery((AppDbContext db, string user, DateTime cutoff, CancellationToken ct) =>
            db.Settlements.Where(s => s.UserId == user &&
                (s.Status == SettlementStatus.Pending || s.Status == SettlementStatus.Processing))
                .OrderBy(s => s.CreatedAtUtc).ThenBy(s => s.Id)
                .Select(s => new Snapshot(s.Id, s.Amount, s.CreatedAtUtc, s.CompletedAtUtc, s.Status,
                    s.FailureReason != null || s.ReservedAtUtc == null && s.Status == SettlementStatus.Pending ||
                    s.ReservedAtUtc < cutoff && s.StripeTransferId == null))
                .FirstOrDefault());

    internal static readonly Func<AppDbContext, string, CancellationToken, Task<Snapshot?>> Last =
        EF.CompileAsyncQuery((AppDbContext db, string user, CancellationToken ct) =>
            db.Settlements.Where(s => s.UserId == user && s.Status == SettlementStatus.Completed)
                .OrderByDescending(s => s.CompletedAtUtc ?? s.CreatedAtUtc).ThenByDescending(s => s.Id)
                .Select(s => new Snapshot(s.Id, s.Amount, s.CreatedAtUtc, s.CompletedAtUtc, s.Status, false))
                .FirstOrDefault());

    internal static readonly Func<AppDbContext, string, DateTime?, Guid, int, int, IAsyncEnumerable<LedgerLine>> Ledger =
        EF.CompileAsyncQuery((AppDbContext db, string user, DateTime? before, Guid id, int source, int take) =>
            db.Earnings.Where(e => e.ProviderUserId == user && e.Status == EarningStatus.Paid)
                .Select(e => new { e.Id, e.Amount, At = e.PaidAtUtc ?? e.CreatedAtUtc, Source = 0,
                    TaskId = (Guid?)e.TaskId, Status = (int)e.Status, ProviderCost = (decimal?)null })
                .Concat(db.Withdrawals.Where(w => w.RequestorUserId == user && w.Status == WithdrawalStatus.Settled)
                    .Select(w => new { w.Id, w.Amount, At = w.SettledAtUtc ?? w.CreatedAtUtc, Source = 1,
                        TaskId = (Guid?)w.TaskId, Status = (int)w.Status, ProviderCost = w.Subtask.CostUsd }))
                .Concat(db.Payments.Where(p => p.UserId == user && p.Status == PaymentStatus.Paid)
                    .Select(p => new { p.Id, Amount = p.Amount - p.RefundedAmount, At = p.SettledAtUtc ?? p.CreatedAtUtc,
                        Source = 2, TaskId = (Guid?)null, Status = (int)p.Status, ProviderCost = (decimal?)null }))
                .Concat(db.Settlements.Where(s => s.UserId == user && s.Status != SettlementStatus.Failed &&
                        (s.Status != SettlementStatus.Pending || s.ReservedAtUtc != null))
                    .Select(s => new { s.Id, s.Amount, At = s.ReservedAtUtc ?? s.CreatedAtUtc, Source = 3,
                        TaskId = (Guid?)null, Status = (int)s.Status, ProviderCost = (decimal?)null }))
                .Where(x => before == null || db.Users.Any(u => u.Id == user && u.IsActive))
                .Where(x => before == null || x.At < before || x.At == before &&
                    (x.Id.CompareTo(id) < 0 || x.Id == id && x.Source > source))
                .OrderByDescending(item => item.At).ThenByDescending(item => item.Id).ThenBy(item => item.Source)
                .Take(take)
                .Select(x => new LedgerLine(x.Id, x.Amount, x.At, x.Source, x.TaskId, x.Status, x.ProviderCost)));
}
