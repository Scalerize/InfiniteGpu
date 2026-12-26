using System.Collections.Concurrent;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Compute.Cluster;

namespace InfiniteGPU.ExecutionTests;

internal sealed partial class BrokerScenarios
{
    private sealed record PaidGroup(Group Group, WorkerResult[] Reports);
    private readonly ConcurrentQueue<PaidGroup> _paidGroups = new();
    private readonly Dictionary<Guid, WorkerLease[]> _previousAttempts = [];
    private (Guid Slow, Guid Fast)? _speedComparison;

    private sealed record Invoice(Guid Id, string Requester, decimal Balance, TaskState Status,
        string? Rates, decimal Reserved, decimal? Charged);
    private sealed record Attempt(Guid Job, Guid Id, int Rank, int Shards, int Prior, Guid? PreviousDevice,
        Guid? ReplacedBy, SubtaskStatus Status, Guid? Device, string? Provider, Guid? LeaseId,
        Guid? LeaseDevice, string? LeaseProvider, DateTime? Released, decimal? Cost, string? Meter, string? Receipt,
        string? Payee, decimal? Credit, decimal? ProviderBalance, Entity.EarningStatus? Payment,
        string? Payer, decimal? Debit, Entity.WithdrawalStatus? Withdrawal);

    // Check an entire run of the harness in two round trips, after performance measurements.
    private static readonly Func<AppDbContext, Guid[], IAsyncEnumerable<Invoice>> Invoices =
        EF.CompileAsyncQuery((AppDbContext db, Guid[] jobs) =>
            db.Tasks.AsNoTracking().Where(t => jobs.Contains(t.Id)).Select(t =>
                new Invoice(t.Id, t.UserId, t.User.Balance, t.Status, t.PricingJson, t.EstimatedCost, t.ChargedUsd)));

    // Include replaced rows deliberately. Duplicate leases or payments produce duplicate rows
    // and fail the identity check instead of being hidden by aggregate totals or First().
    private static readonly Func<AppDbContext, Guid[], IAsyncEnumerable<Attempt>> Attempts =
        EF.CompileAsyncQuery((AppDbContext db, Guid[] jobs) =>
            from s in db.Subtasks.IgnoreQueryFilters().AsNoTracking()
            where jobs.Contains(s.TaskId) && s.Cooperative
            from lease in s.ExecutionLeases.DefaultIfEmpty()
            from credit in s.Earnings.DefaultIfEmpty()
            from debit in s.Withdrawals.DefaultIfEmpty()
            select new Attempt(s.TaskId, s.Id, s.ShardIndex, s.ShardCount, s.PriorAttempts, s.PreviousDeviceId,
                s.ReplacedById, s.Status, s.DeviceId, s.AssignedProviderId,
                (Guid?)lease!.Id, (Guid?)lease!.DeviceId, lease!.ProviderUserId, lease!.ReleasedAtUtc,
                s.CostUsd, s.MeterJson, s.ReceiptJson, credit!.ProviderUserId, (decimal?)credit!.Amount,
                (decimal?)credit!.Provider.Balance, (Entity.EarningStatus?)credit!.Status,
                debit!.RequestorUserId, (decimal?)debit!.Amount, (Entity.WithdrawalStatus?)debit!.Status));

    private async Task CheckPaymentsAsync(bool inspectPlans = false)
    {
        var groups = _paidGroups.ToDictionary(p => p.Group.Job.TaskId);
        Require(groups.Count > 0);
        var ids = groups.Keys.ToArray();
        await using var db = database.Open();
        database.Sql.Reset();
        database.Sql.CaptureNextSelect = inspectPlans;
        var invoices = await Invoices(db, ids).ToArrayAsync(_ct);
        if (inspectPlans) await database.Sql.InspectPlanAsync("broker invoices", db, _ct);
        database.Sql.CaptureNextSelect = inspectPlans;
        var attempts = await Attempts(db, ids).ToArrayAsync(_ct);
        if (inspectPlans) await database.Sql.InspectPlanAsync("broker attempts and receipts", db, _ct);
        Require(database.Sql.Statements.Length == 2 && invoices.Length == groups.Count);
        Require(attempts.Length == groups.Values.Sum(p => p.Group.Leases.Length) + _previousAttempts.Values.Sum(a => a.Length));
        var entries = attempts.ToDictionary(a => a.Id);
        foreach (var invoice in invoices)
        {
            var (group, reports) = groups[invoice.Id];
            var price = FrozenPrice.Restore(Present(invoice.Rates));
            Require(price.Unit == "token" && invoice.Reserved == price.Maximum &&
                invoice.Status == TaskState.Completed && invoice.Charged > 0 && invoice.Charged <= invoice.Reserved);
            var prior = _previousAttempts.GetValueOrDefault(invoice.Id);
            var usage = Present(reports[0].Usage);
            int generated = usage.GeneratedTokens.Sum();
            Require(group.Leases.Select(l => l.DeviceId).Distinct().Count() == group.Leases.Length);
            decimal debit = 0, unrounded = 0;
            for (int i = 0; i < group.Leases.Length; ++i)
            {
                var lease = group.Leases[i];
                var row = entries[lease.SubtaskId];
                VerifyAttempt(row, lease, invoice.Id, i, group.Leases.Length);
                Require(row is { Status: SubtaskStatus.Completed, ReplacedBy: null } &&
                    row.Prior == (prior == null ? 0 : 1) && row.PreviousDevice == prior?[i].DeviceId);
                if (prior != null)
                {
                    var previous = entries[prior[i].SubtaskId];
                    VerifyAttempt(previous, prior[i], invoice.Id, i, group.Leases.Length);
                    Require(previous is { Status: SubtaskStatus.Failed, Prior: 0, Cost: null, Meter: null, Receipt: null,
                        Credit: null, Debit: null } && previous.Id != row.Id && previous.ReplacedBy == row.Id);
                }

                var meter = Present(JsonSerializer.Deserialize<Meter>(Present(row.Meter)));
                var line = Present(JsonSerializer.Deserialize<Line>(Present(row.Receipt), JsonSerializerOptions.Web));
                var seconds = (decimal)reports[i].DurationTicks / TimeSpan.TicksPerSecond;
                decimal Effort(int rank) => group.Job.Layers[rank].Slice is { } slice ?
                    slice.Fraction(group.Job.Model.Config.Shape) * group.Job.Model.Config.NumHiddenLayers :
                    group.Job.Layers[rank].Count;
                Require(meter is { Engine: "cpu", Phase: "language-stage", RamBytes: > 0, VideoBytes: 0 } &&
                    meter.RamBytes <= 8L << 20 && meter.ActiveSeconds == seconds && meter.Effort == Effort(i));
                Require(meter.Input == (i == 0 ? usage.PromptTokens : 0) && meter.Output == (i == 0 ? generated : 0));
                var weight = Effort(i) / Enumerable.Range(0, group.Leases.Length).Sum(Effort);
                var reference = (usage.PromptTokens * price.InputTime + generated * price.OutputTime) * weight;
                var speed = reference / seconds;
                var share = Math.Clamp(.75m + .10m * speed, .80m, .90m);
                var ram = Math.Min(1m, meter.RamBytes / (price.RamBytes * weight));
                var rates = price.Rates;
                var factor = .55m * rates.CpuMultiplier + .10m * rates.RamMultiplier * ram;
                var raw = rates.GlobalMultiplier * rates.CustomerFactor * rates.InferenceMultiplier *
                    (usage.PromptTokens * price.InputRate + generated * price.OutputRate) * weight * factor;
                unrounded += raw;
                Require(line.SubtaskId == row.Id && line.Engine == meter.Engine && line.Phase == meter.Phase &&
                    line.Weight == weight && line.NormalizedSeconds == reference && line.ActiveSeconds == seconds &&
                    line.Speed == speed && line.ProviderShare == share && line.RamFraction == ram &&
                    line.VideoFraction == 0 && line.Factor == factor);
                Require(line.Debit >= FloorUsd(raw) && line.Debit <= FloorUsd(raw) + .000000000001m &&
                    line.Credit == FloorUsd(share * line.Debit));
                Require(row.Payment == Entity.EarningStatus.Paid && row.Payee == lease.ProviderId &&
                    row.Withdrawal == Entity.WithdrawalStatus.Settled && row.Payer == invoice.Requester &&
                    row.Cost == line.Credit && row.Credit == line.Credit && row.Debit == line.Debit);
                debit += line.Debit;
            }
            Require(debit == invoice.Charged && debit == FloorUsd(unrounded));
        }

        foreach (var owner in invoices.GroupBy(t => t.Requester))
        {
            var initial = owner.Key is ApiOwner or "stream-owner" ? 10m : 20m;
            Require(owner.Select(t => t.Balance).Distinct().Single() == initial - owner.Sum(t => t.Charged));
        }
        foreach (var provider in attempts.Where(a => a.Credit != null).GroupBy(a => a.Payee))
            Require(provider.Select(a => a.ProviderBalance).Distinct().Single() == provider.Sum(a => a.Credit));
        if (_speedComparison is { } pair)
        {
            var fast = attempts.Where(a => a.Job == pair.Fast).ToArray();
            var slow = attempts.Where(a => a.Job == pair.Slow).ToArray();
            Require(fast.Length == 2 && slow.Length == 2 && fast.Sum(a => a.Debit) == slow.Sum(a => a.Debit) &&
                fast.Sum(a => a.Credit) > slow.Sum(a => a.Credit));
            Console.WriteLine($"PASS equal useful work, same debit {fast.Sum(a => a.Debit):F12} USD, " +
                $"fast/slow provider credits {fast.Sum(a => a.Credit):F12}/{slow.Sum(a => a.Credit):F12} USD.");
        }
        var paid = attempts.Count(a => a.Credit != null);
        Console.WriteLine($"PASS {groups.Count} settled tasks, {paid} paid receipts, superseded attempts {attempts.Length - paid}, " +
            "one PC per subtask, exact charges and account balances in 2 EF reads.");
    }

    private static void VerifyAttempt(Attempt row, WorkerLease lease, Guid job, int rank, int count) =>
        Require(row.Job == job && row.Rank == rank && row.Shards == count && row.Device == lease.DeviceId &&
            row.Provider == lease.ProviderId && row.LeaseId == lease.LeaseId && row.LeaseDevice == row.Device &&
            row.LeaseProvider == row.Provider && row.Released != null);

    private static decimal FloorUsd(decimal value) => decimal.Floor(value * 1_000_000_000_000m) / 1_000_000_000_000m;
}
