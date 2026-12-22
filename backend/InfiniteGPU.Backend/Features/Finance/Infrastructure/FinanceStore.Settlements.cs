using InfiniteGPU.Backend.Data.Entities;
using InfiniteGPU.Backend.Features.Auth.Infrastructure;
using InfiniteGPU.Backend.Features.Finance.Application;
using InfiniteGPU.Backend.Features.Finance.Commands;
using InfiniteGPU.Backend.Features.Finance.Domain;
using Microsoft.EntityFrameworkCore;

namespace InfiniteGPU.Backend.Features.Finance.Infrastructure;

internal sealed partial class FinanceStore
{
    internal Task<Outgoing?> FindOutgoingAsync(Guid id, string user, CancellationToken ct) =>
        FinanceQueries.ByOwner(db, id, user, ct);

    internal Task<Outgoing?> ReserveAsync(CreateSettlementCommand command, string accountId, CancellationToken ct) =>
        AtomicAsync<Outgoing>(async token =>
        {
            if (command.RequestId == Guid.Empty || !FinancePolicy.TryCents(command.Amount, out _)) return null;
            // Serialize withdrawals of the same user's earnings, including concurrent compute spending.
            // A second transaction must read the first reservation before it recalculates the eligible amount.
            var stamp = Guid.NewGuid().ToString();
            if (await db.Users.Where(u => u.Id == command.UserId && u.IsActive && u.StripeConnectedAccountId == accountId)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(u => u.ConcurrencyStamp, stamp), token) != 1)
                return null;
            // The account lookup can take several seconds. Check a stamped JWT again under the
            // balance lock before creating an irreversible spending instruction.
            if (command.SessionVersion != null &&
                !await SessionStore.MatchesAsync(db, command.UserId, command.SessionVersion, token)) return null;

            var existing = await FindOutgoingAsync(command.RequestId, command.UserId, token);
            if (existing is not null) return existing.Amount == command.Amount && existing.AccountId == accountId
                ? existing : null;

            var wallet = await FindWalletAsync(command.UserId, token);
            if (wallet is null || wallet.UserId != command.UserId || wallet.ConnectedAccountId != accountId ||
                wallet.Withdrawable < command.Amount)
                return null;
            var required = command.Amount + wallet.Reserved;
            var debited = await db.Users.Where(u => u.Id == command.UserId && u.IsActive &&
                    u.StripeConnectedAccountId == accountId && u.ConcurrencyStamp == stamp && u.Balance >= required)
                .ExecuteUpdateAsync(setters => setters.SetProperty(u => u.Balance, u => u.Balance - command.Amount), token);
            if (debited != 1) return null;

            var now = Now;
            db.Settlements.Add(new Settlement
            {
                Id = command.RequestId, UserId = command.UserId, Amount = command.Amount, Status = SettlementStatus.Pending,
                ConnectedAccountId = accountId, ReservedAtUtc = now, CreatedAtUtc = now,
                BankAccountDetails = string.Empty
            });
            return new Outgoing(command.RequestId, command.UserId, command.Amount, SettlementStatus.Pending, accountId,
                null, null, now, null, false, null);
        }, ct);

    internal async Task<Outgoing?> ApplyTransferAsync(Funding transfer, CancellationToken ct)
    {
        if (transfer.OperationId == Guid.Empty || !FinancePolicy.IsGatewayId(transfer.Id, "tr_", 128) ||
            !FinancePolicy.IsGatewayId(transfer.AccountId, "acct_", 128) || transfer.Amount < 1 ||
            transfer.Currency != "usd" || transfer.ReversedAmount < 0 || transfer.ReversedAmount > transfer.Amount)
            return null;
        var amount = transfer.Amount / 100m;
        if (transfer.ReversedAmount == transfer.Amount)
            return await ReleaseAsync(transfer.OperationId, transfer.AccountId, amount, transfer.Id, ct);

        var now = Now;
        var review = transfer.ReversedAmount > 0;
        var completed = !transfer.Manual && !review;
        var records = db.Settlements.Where(s => s.Id == transfer.OperationId &&
                EF.Functions.Collate(s.ConnectedAccountId!, "Latin1_General_100_BIN2") == transfer.AccountId &&
                s.ReservedAtUtc != null && s.ReleasedAtUtc == null && s.Amount == amount &&
                s.Status == SettlementStatus.Pending && s.FundingTransferId == null);
        var changed = await records.ExecuteUpdateAsync(setters => setters
            .SetProperty(s => s.FundingTransferId, transfer.Id)
            .SetProperty(s => s.Status, completed ? SettlementStatus.Completed : SettlementStatus.Processing)
            .SetProperty(s => s.CompletedAtUtc, completed ? now : (DateTime?)null)
            .SetProperty(s => s.FailureReason, review ? "Partial transfer reversal requires reconciliation" : null)
            .SetProperty(s => s.UpdatedAtUtc, now), ct);

        if (changed == 0 && review)
        {
            changed = await db.Settlements.Where(s => s.Id == transfer.OperationId &&
                    EF.Functions.Collate(s.ConnectedAccountId!, "Latin1_General_100_BIN2") == transfer.AccountId &&
                    EF.Functions.Collate(s.FundingTransferId!, "Latin1_General_100_BIN2") == transfer.Id &&
                    s.Amount == amount && s.ReleasedAtUtc == null &&
                    (s.Status == SettlementStatus.Processing || s.Status == SettlementStatus.Completed))
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(s => s.Status, SettlementStatus.Processing)
                    .SetProperty(s => s.FailureReason, "Partial transfer reversal requires reconciliation")
                    .SetProperty(s => s.UpdatedAtUtc, now), ct);
        }

        var current = await FinanceQueries.ByDestination(db, transfer.OperationId, transfer.AccountId, ct);
        return current is not null && (!review || changed == 1 || current.Released.HasValue || current.NeedsReview) &&
            current.AccountId == transfer.AccountId &&
            current.TransferId == transfer.Id && current.Amount == amount ? current : null;
    }

    // Only a definitive rejection before funding, or an exact full reversal of that transfer, restores credit.
    // A disconnected client, a timed-out POST or a failed bank payout cannot prove the funds came back.
    internal Task<Outgoing?> ReleaseAsync(Guid id, string accountId, decimal amount, string? reversedTransfer,
        CancellationToken ct) =>
        AtomicAsync<Outgoing>(async token =>
        {
            var current = await FinanceQueries.ByDestination(db, id, accountId, token);
            if (current is null || current.AccountId != accountId || current.Amount != amount ||
                current.Reserved is null || current.TransferId != null && current.TransferId != reversedTransfer) return null;
            if (current.Released.HasValue)
                return current.TransferId == reversedTransfer ? current : null;

            // Take the account lock before writing the settlement, in the same order as ReserveAsync.
            // A second delivery may already have restored the balance while we waited.
            var stamp = Guid.NewGuid().ToString();
            if (await db.Users.Where(u => u.Id == current.UserId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(u => u.ConcurrencyStamp, stamp), token) != 1)
                return null;
            var now = Now;
            var records = db.Settlements.Where(s => s.Id == id && s.UserId == current.UserId && s.Amount == amount &&
                s.ConnectedAccountId == accountId && s.ReservedAtUtc != null && s.ReleasedAtUtc == null);
            records = reversedTransfer is null
                ? records.Where(s => s.Status == SettlementStatus.Pending && s.FundingTransferId == null)
                : records.Where(s => EF.Functions.Collate(s.FundingTransferId!, "Latin1_General_100_BIN2") == reversedTransfer ||
                    s.Status == SettlementStatus.Pending && s.FundingTransferId == null);
            var reason = reversedTransfer is null ? "Transfer declined" : "Transfer reversed";
            var changed = await records.ExecuteUpdateAsync(setters => setters
                .SetProperty(s => s.FundingTransferId, reversedTransfer)
                .SetProperty(s => s.Status, SettlementStatus.Failed)
                .SetProperty(s => s.FailureReason, reason)
                .SetProperty(s => s.ReleasedAtUtc, now)
                .SetProperty(s => s.UpdatedAtUtc, now), token);
            if (changed == 0)
            {
                var previous = await FinanceQueries.ByDestination(db, id, accountId, token);
                return previous?.Released != null && previous.UserId == current.UserId && previous.AccountId == accountId &&
                    previous.Amount == amount && previous.TransferId == reversedTransfer ? previous : null;
            }
            if (changed != 1 || !await ApplyBalanceAsync(current.UserId, current.Amount, token)) return null;
            return current with { Status = SettlementStatus.Failed, TransferId = reversedTransfer, Released = now };
        }, ct);

    internal async Task<Outgoing?> ApplyPayoutAsync(BankPayout payout, CancellationToken ct)
    {
        if (payout.Amount < 1 || payout.Currency != "usd" || !FinancePolicy.IsGatewayId(payout.Id, "po_") ||
            !FinancePolicy.IsGatewayId(payout.AccountId, "acct_", 128)) return null;
        var current = payout.OperationId.HasValue
            ? await FinanceQueries.ByDestination(db, payout.OperationId.Value, payout.AccountId, ct)
            : await FinanceQueries.ByPayout(db, payout.Id, payout.AccountId, ct);
        if (current is null || current.AccountId != payout.AccountId || current.Amount != payout.Amount / 100m ||
            (current.Status == SettlementStatus.Completed && current.PayoutId == null) ||
            (current.PayoutId != null && current.PayoutId != payout.Id) ||
            (current.PayoutId == null && (current.TransferId == null || current.TransferId != payout.TransferId)) ||
            (current.TransferId != null && payout.TransferId != null && current.TransferId != payout.TransferId))
            return null;
        if (current.Status == SettlementStatus.Failed || current.Released.HasValue) return current;

        bool failed = payout.Status is "failed" or "canceled";
        bool paid = payout.Status == "paid";
        if (!paid && !failed && payout.Status is not ("pending" or "in_transit")) return null;
        var now = Now;
        var changed = await db.Settlements.Where(s => s.Id == current.Id && s.UserId == current.UserId &&
                (s.ConnectedAccountId ?? s.User.StripeConnectedAccountId) == payout.AccountId &&
                s.ReleasedAtUtc == null && s.Amount == current.Amount &&
                (s.Status == SettlementStatus.Processing ||
                    failed && s.Status == SettlementStatus.Completed && s.StripeTransferId == payout.Id) &&
                (s.StripeTransferId == payout.Id ||
                    s.StripeTransferId == null && s.FundingTransferId == payout.TransferId && s.FundingTransferId != null) &&
                s.FailureReason == null)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(s => s.StripeTransferId, payout.Id)
                .SetProperty(s => s.Status, paid ? SettlementStatus.Completed : SettlementStatus.Processing)
                .SetProperty(s => s.FailureReason, failed ? "Bank payout failed. Reconcile connected account funds." : null)
                .SetProperty(s => s.CompletedAtUtc, paid ? now : (DateTime?)null)
                .SetProperty(s => s.UpdatedAtUtc, now), ct);
        if (changed == 1) return current with { PayoutId = payout.Id,
            Status = paid ? SettlementStatus.Completed : SettlementStatus.Processing, NeedsReview = failed };
        return await FinanceQueries.ByPayout(db, payout.Id, payout.AccountId, ct);
    }

    internal async Task<IReadOnlyList<Outgoing>> RetryableAsync(DateTime since, DateTime before, int take,
        CancellationToken ct)
    {
        var result = new List<Outgoing>(take);
        await foreach (var item in FinanceQueries.Retryable(db, since, before, take).WithCancellation(ct))
            result.Add(item);
        return result;
    }

    internal Task<int> RecordAttemptAsync(Outgoing item, DateTime now, CancellationToken ct) =>
        db.Settlements.Where(s => s.Id == item.Id && s.UserId == item.UserId && s.Status == item.Status &&
            s.ReleasedAtUtc == null && s.ReservedAtUtc == item.Reserved && s.FailureReason == null &&
            s.UpdatedAtUtc == item.Updated &&
            s.User.IsActive && s.User.StripeConnectedAccountId == item.AccountId && s.ConnectedAccountId == item.AccountId &&
            s.FundingTransferId == item.TransferId && s.StripeTransferId == item.PayoutId)
        .ExecuteUpdateAsync(setters => setters.SetProperty(s => s.UpdatedAtUtc, now), ct);
}
