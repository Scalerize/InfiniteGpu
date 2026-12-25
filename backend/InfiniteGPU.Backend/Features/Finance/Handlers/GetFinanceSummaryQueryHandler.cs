using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Data.Entities;
using InfiniteGPU.Backend.Features.Finance.Domain;
using InfiniteGPU.Backend.Features.Finance.Infrastructure;
using InfiniteGPU.Backend.Features.Finance.Models;
using InfiniteGPU.Backend.Features.Finance.Queries;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Finance.Handlers;

internal sealed class GetFinanceSummaryQueryHandler(
    AppDbContext db, TimeProvider time, IOptions<FinanceOptions> options, IDataProtectionProvider protection)
{
    public async Task<FinanceSummaryDto?> Handle(GetFinanceSummaryQuery request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.UserId)) return null;
        var now = time.GetUtcNow().UtcDateTime;
        var user = request.UserId;
        var totals = await StatementQueries.Account(db, user, now.AddDays(-1), ct);
        if (totals is null) return null;
        var next = await StatementQueries.Next(db, user, now.AddHours(-options.Value.ReplayHours), ct);
        var previous = await StatementQueries.Last(db, user, ct);
        var page = await ReadPage(user, totals.Balance, null, ct);
        return new FinanceSummaryDto(totals.Balance, totals.Earned + totals.PaidIn, totals.Spent + totals.Committed,
            totals.EarnedToday + totals.PaidInToday, totals.SpentToday + totals.CommittedToday, totals.Pending,
            Map(next), Map(previous), now, page.LedgerEntries, new UserInfoDto(totals.Country, totals.Connected),
            FinancePolicy.Withdrawable(totals.Balance - totals.Reserved, totals.Earned, totals.Committed),
            options.Value.MinimumSettlementUsd, totals.Reserved, totals.Balance - totals.Reserved, page.NextCursor);
    }

    private sealed record Cursor(DateTime At, Guid Id, int Source, decimal Balance);

    private IDataProtector Protector(string user) => protection.CreateProtector("Finance.Ledger.v1", user);

    public async Task<FinanceLedgerPage?> NextPage(string user, string token, CancellationToken ct)
    {
        Cursor? cursor;
        try
        {
            cursor = JsonSerializer.Deserialize<Cursor>(Protector(user).Unprotect(token));
        }
        catch (CryptographicException)
        {
            return null;
        }
        return cursor is null ? null : await ReadPage(user, cursor.Balance, cursor, ct);
    }

    private async Task<FinanceLedgerPage> ReadPage(string user, decimal running, Cursor? cursor, CancellationToken ct)
    {
        var take = options.Value.LedgerPageSize;
        var entries = new List<FinanceLedgerEntryDto>(take);
        LedgerLine? last = null;
        await foreach (var row in StatementQueries.Ledger(db, user, cursor?.At, cursor?.Id ?? Guid.Empty,
            cursor?.Source ?? 0, take + 1).WithCancellation(ct))
        {
            if (entries.Count == take && last != null)
            {
                var next = new Cursor(last.Occurred, last.Id, last.Source, running);
                return new FinanceLedgerPage(entries, Protector(user).Protect(JsonSerializer.Serialize(next)));
            }
            last = row;
            var (kind, title, detail, source) = row.Source switch
            {
                0 => (FinanceLedgerEntryKind.Credit, "Compute earnings", $"Task {row.TaskId:N}", "escrow"),
                1 => (FinanceLedgerEntryKind.Debit, "Compute charge", DescribeCharge(row), "escrow"),
                2 => (FinanceLedgerEntryKind.Credit, "Account top-up", "Payment received", "topup"),
                _ => (FinanceLedgerEntryKind.Debit, "Settlement", row.Status == (int)SettlementStatus.Completed
                    ? "Transferred to your Stripe account" : "Funds reserved", "settlement")
            };
            entries.Add(new FinanceLedgerEntryDto(row.Id.ToString(), kind, title, detail, row.Amount,
                Utc(row.Occurred), running, row.TaskId, source));
            running += kind == FinanceLedgerEntryKind.Credit ? -row.Amount : row.Amount;
        }

        return new FinanceLedgerPage(entries, null);
    }

    private static string DescribeCharge(LedgerLine row) =>
        row.ProviderCost is decimal cost && cost > 0 && cost * 1.2m == row.Amount
            ? FormattableString.Invariant($"Task {row.TaskId:N} · ${cost:0.00####} × 1.2")
            : $"Task {row.TaskId:N}";

    private static FinancePayoutSnapshotDto? Map(Snapshot? row) => row is null ? null :
        new FinancePayoutSnapshotDto($"settlement:{row.Id}", row.Amount, Utc(row.CreatedAt),
            row.CompletedAt.HasValue ? Utc(row.CompletedAt.Value) : null, 1, row.Status, row.Review);

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
