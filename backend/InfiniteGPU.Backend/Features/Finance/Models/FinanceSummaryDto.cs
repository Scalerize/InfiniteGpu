using InfiniteGPU.Backend.Data.Entities;

namespace InfiniteGPU.Backend.Features.Finance.Models;

public enum FinanceLedgerEntryKind { Credit, Debit }

public sealed record FinanceSummaryDto(
    decimal Balance,
    decimal TotalCredits,
    decimal TotalDebits,
    decimal CreditsLast24Hours,
    decimal DebitsLast24Hours,
    decimal PendingBalance,
    FinancePayoutSnapshotDto? NextPayout,
    FinancePayoutSnapshotDto? PreviousPayout,
    DateTime GeneratedAtUtc,
    IReadOnlyList<FinanceLedgerEntryDto> LedgerEntries,
    UserInfoDto UserInfo,
    decimal WithdrawableBalance,
    int MinimumSettlementUsd, decimal ReservedUsd = 0m, decimal AvailableBalance = 0m,
    string? NextCursor = null);

public sealed record FinanceLedgerPage(IReadOnlyList<FinanceLedgerEntryDto> LedgerEntries, string? NextCursor);

public sealed record UserInfoDto(string? Country, bool HasConnectedAccount);

public sealed record FinancePayoutSnapshotDto(
    string Reference, decimal Amount, DateTime? InitiatedAtUtc, DateTime? SettledAtUtc,
    int EntryCount, SettlementStatus Status, bool NeedsReview);

public sealed record FinanceLedgerEntryDto(
    string EntryId, FinanceLedgerEntryKind Kind, string Title, string? Detail, decimal Amount,
    DateTime OccurredAtUtc, decimal BalanceAfter, Guid? TaskId, string Source);
