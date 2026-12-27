using System.Globalization;
using InfiniteGPU.Backend.Features.Finance.Models;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Contracts.Models;
using State = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.OnnxClusterTests;

internal sealed partial class Requester
{
    // Wire contracts are intentionally independent of the server's internal evidence records.
    private sealed record Quote(string RateVersion, string Profile, string Unit, int Units, string MaximumUsd,
        string Currency, bool? TransfersBilled, string? QuoteId);
    private sealed record Receipt(Guid TaskId, State Status, string RateVersion, string Profile, string Unit,
        int ItemCount, string MaximumUsd, string ReservedUsd, string ChargedUsd, string ProviderUsd, string FeeUsd,
        bool? TransfersBilled, Line[] Lines, bool Synthetic, Guid? TemplateId, int? Version,
        int? MaxTrainingSteps = null, int? BilledTrainingSteps = null);
    private sealed record Line(Guid SubtaskId, string Engine, string Phase, long RamBytes, long VideoBytes,
        decimal ActiveSeconds, decimal NormalizedSeconds, decimal Speed, decimal MemoryFactor, decimal Weight,
        string ChargedUsd, string ProviderUsd);
    private sealed record Topology(Guid TaskId, State Status, int Devices, Node[] Nodes, bool Synthetic);
    private sealed record Node(Guid SubtaskId, string Pc, SubtaskStatus Status, string Phase, int Level,
        Guid[] Predecessors, decimal DurationSeconds, string ChargedUsd, int? Round = null);

    private const decimal Precision = 0.000000000001m;
    private static decimal Floor(decimal value) => decimal.Floor(value / Precision) * Precision;

    private static decimal Usd(string value)
    {
        if (!decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount) ||
            amount != Floor(amount)) throw new InvalidDataException("A USD amount was missing or lost precision.");
        return amount;
    }

    private async Task<Quote> QuoteAsync(RateCard rates, CancellationToken ct)
    {
        var quote = await ApiAsync<Quote>("/api/quotes", new { profile = "cpu", items = 1 }, ct);
        var maximum = rates.Compute(1, 1, 0, false, false).Maximum;
        Check(quote is { Profile: "cpu", Unit: "item", Units: 1, Currency: "USD", TransfersBilled: false } &&
            quote.RateVersion == rates.Version && Usd(quote.MaximumUsd) == maximum && maximum > 0,
            "CPU quote differs from the configured rate for one request");
        return quote;
    }

    private Task<Receipt> ReceiptAsync(Guid taskId, CancellationToken ct) =>
        ApiAsync<Receipt>($"/api/tasks/{taskId:D}/receipt", null, ct);

    private Task<FinanceSummaryDto> SummaryAsync(CancellationToken ct, string? token = null) =>
        ApiAsync<FinanceSummaryDto>("/api/finance/summary", null, ct, token);

    private async Task VerifyRepeatedStageAsync(Guid job, SubtaskDto[] stages, Guid first, CancellationToken ct,
        int? trainingSteps = null, bool commit = false)
    {
        var receipt = await ReceiptAsync(job, ct);
        var wallet = await SummaryAsync(ct);
        var fees = receipt.Lines.Select(line => Usd(line.ChargedUsd)).Where(amount => amount > 0).Order().ToArray();
        var debits = wallet.LedgerEntries.Where(e => e.TaskId == job && e.Kind == FinanceLedgerEntryKind.Debit)
            .Select(e => e.Amount).Order();
        Check(stages.Single(stage => stage.Id == first).ExecutionSpec?.Partition?.IsTerminal == commit &&
            receipt.MaxTrainingSteps == trainingSteps && receipt.BilledTrainingSteps == trainingSteps &&
            receipt is { Status: State.Completed, ItemCount: 1, TransfersBilled: false } &&
            receipt.Lines.Length == stages.Length && stages.Select(stage => stage.Id).ToHashSet()
                .SetEquals(receipt.Lines.Select(line => line.SubtaskId)) &&
            Usd(receipt.ReservedUsd) == 0 && Usd(receipt.ChargedUsd) == fees.Sum() &&
            fees.Sum() <= Usd(receipt.MaximumUsd) && (fees.Length == 0) == Personal &&
            debits.SequenceEqual(fees), "A repeated stage receipt changed the billed work.");
        Console.WriteLine($"Verified replayed {(commit ? "commit" : "stage")}, one receipt per lease and no transfer charge.");
    }

    private async Task VerifyHoldAsync(TaskDto created, Quote quote, FirstDownload download, CancellationToken ct)
    {
        try
        {
            await download.WaitAsync(ct);
            var held = await ReceiptAsync(created.Id, ct);
            var wallet = await SummaryAsync(ct);
            decimal maximum = Usd(quote.MaximumUsd);
            Check(created.EstimatedCost == maximum && held.TaskId == created.Id && created.Synthetic == held.Synthetic &&
                held.TemplateId == created.TemplateId && held.Version == created.TemplateVersion &&
                held.Status is State.Pending or State.Assigned or State.InProgress &&
                held.TransfersBilled == false && Usd(held.MaximumUsd) == maximum && Usd(held.ReservedUsd) == maximum &&
                Usd(held.ChargedUsd) == 0 && Usd(held.ProviderUsd) == 0 && held.Lines.Length == 0,
                "a transfer was charged or the quote was not held during the compiler download");
            var starting = Personal ? 0 : OpeningBalance;
            Check(wallet.Balance == starting && wallet.ReservedUsd == maximum &&
                wallet.AvailableBalance == starting - maximum && wallet.LedgerEntries.Count == 0,
                "a hold must only reduce available funds");
        }
        finally { download.Resume(); }
    }

    private async Task VerifySettlementAsync(Receipt receipt, Quote quote, RateCard rates, SubtaskDto[] jobs,
        IReadOnlyDictionary<Guid, Lease> leases, IReadOnlyDictionary<string, string> tokens, TimeSpan held,
        CancellationToken ct)
    {
        Guid taskId = jobs[0].TaskId;
        var after = await ReceiptAsync(taskId, ct);
        Check(SameReceipt(receipt, after),
            "retrieving outputs changed the receipt");
        Check(receipt is { Status: State.Completed, ItemCount: 1, TransfersBilled: false } &&
            receipt.TaskId == taskId && receipt.RateVersion == quote.RateVersion && receipt.Unit == quote.Unit &&
            receipt.Profile == quote.Profile && receipt.MaximumUsd == quote.MaximumUsd && Usd(receipt.ReservedUsd) == 0,
            "the final receipt changed the unit, rate, hold or transfer policy");

        var lines = receipt.Lines.ToDictionary(l => l.SubtaskId);
        Check(lines.Keys.ToHashSet().SetEquals(leases.Keys), "a billed line does not match exactly one successful lease");
        var graph = await ApiAsync<Topology>($"/api/tasks/{taskId:D}/topology", null, ct);
        Check(graph.Synthetic == receipt.Synthetic, "synthetic flag changed between topology and receipt");
        VerifyGraph(graph, jobs, leases, lines);
        if (Personal)
        {
            var wallet = await SummaryAsync(ct);
            Check(wallet.Balance == 0 && wallet.ReservedUsd == 0 && wallet.LedgerEntries.Count == 0 &&
                Usd(receipt.ChargedUsd) == 0 && Usd(receipt.ProviderUsd) == 0 && Usd(receipt.FeeUsd) == 0 &&
                receipt.Lines.All(l => Usd(l.ChargedUsd) == 0 && Usd(l.ProviderUsd) == 0),
                "personal work produced a charge or credit");
            Console.WriteLine($"PASS personal execution on {graph.Devices} local device(s) with public sharing off, zero balance, no holds or ledger entries.");
            return;
        }
        VerifyMeter(receipt, rates, leases, held);
        if (_mixedOwner != null)
            Check(leases.Values.Any(l => l.ProviderUserId == _mixedOwner && l.ExecutionStageId != null) &&
                leases.Values.Any(l => l.ProviderUserId != _mixedOwner && l.ExecutionStageId != null),
                "expected both personal and network inference for the mixed studio");

        decimal debit = receipt.Lines.Sum(l => Usd(l.ChargedUsd));
        decimal credit = receipt.Lines.Sum(l => Usd(l.ProviderUsd));
        Check(debit > credit && credit > 0 && debit <= Usd(quote.MaximumUsd) && debit == Usd(receipt.ChargedUsd) &&
            credit == Usd(receipt.ProviderUsd) && debit == credit + Usd(receipt.FeeUsd), "receipt totals do not reconcile");
        VerifyLedger(await SummaryAsync(ct), taskId, FinanceLedgerEntryKind.Debit,
            receipt.Lines.Select(l => Usd(l.ChargedUsd)));
        foreach (var (provider, token) in tokens)
        {
            if (provider == _mixedOwner) continue;
            var earnings = receipt.Lines.Where(l => leases[l.SubtaskId].ProviderUserId == provider);
            VerifyLedger(await SummaryAsync(ct, token), taskId, FinanceLedgerEntryKind.Credit,
                earnings.Select(l => Usd(l.ProviderUsd)));
        }
        Console.WriteLine($"PASS {graph.Devices} PC aliases, {lines.Count} receipt lines, {quote.RateVersion} CPU/item. " +
            $"USD max {quote.MaximumUsd}, debit {receipt.ChargedUsd}, providers {receipt.ProviderUsd}, fee {receipt.FeeUsd}. " +
            $"Transfers free, including {held.TotalMilliseconds:F0} ms waiting for the model. All four wallets reconciled.");
    }

    private static void VerifyGraph(Topology graph, SubtaskDto[] jobs, IReadOnlyDictionary<Guid, Lease> leases,
        IReadOnlyDictionary<Guid, Line> lines)
    {
        var nodes = graph.Nodes.ToDictionary(n => n.SubtaskId);
        var compiler = jobs.Single(j => j.ExecutionSpec?.RunMode == "compile").Id;
        var partitions = jobs.Where(j => j.ExecutionSpec?.Partition != null)
            .ToDictionary(j => j.ExecutionSpec!.Partition!.PartitionKey, j => j.Id);
        var machines = graph.Nodes.GroupBy(n => n.Pc).ToArray();
        Check(graph.Status == State.Completed && graph.TaskId == jobs[0].TaskId && graph.Devices == leases.Values.Select(l => l.DeviceId).Distinct().Count() &&
            nodes.Keys.ToHashSet().SetEquals(leases.Keys) && machines.Length == graph.Devices &&
            machines.All(group => group.Key.StartsWith("PC ", StringComparison.Ordinal) &&
                group.Select(n => leases[n.SubtaskId].DeviceId).Distinct().Count() == 1),
            "each topology row must have exactly the alias of the PC that held the lease");
        foreach (var job in jobs)
        {
            var node = nodes[job.Id];
            var line = lines[job.Id];
            var partition = job.ExecutionSpec!.Partition;
            Guid[] parents = job.Id == compiler ? [] : partition!.InputPartitionKeys.Count == 0 ? [compiler] :
                partition.InputPartitionKeys.Select(key => partitions[key]).ToArray();
            Check(node.Status == SubtaskStatus.Completed && node.Phase == line.Phase &&
                node.ChargedUsd == line.ChargedUsd && Math.Abs(node.DurationSeconds - line.ActiveSeconds) < 0.000001m &&
                node.Predecessors.Order().SequenceEqual(parents.Order()) && parents.All(p => nodes[p].Level < node.Level),
                "topology, execution dependencies, measured compute and receipt disagree");
        }
    }

    private static bool SameReceipt(Receipt first, Receipt second) =>
        first with { Lines = second.Lines } == second && first.Lines.SequenceEqual(second.Lines);

    private void VerifyMeter(Receipt receipt, RateCard rates, IReadOnlyDictionary<Guid, Lease> leases,
        TimeSpan held)
    {
        var compiler = receipt.Lines.Single(l => l.Phase == "compile");
        var lease = leases[compiler.SubtaskId];
        var elapsed = lease.ReleasedAtUtc!.Value - lease.AcquiredAtUtc;
        Check(held > TimeSpan.Zero && elapsed.TotalSeconds - (double)compiler.ActiveSeconds >= held.TotalSeconds - .005,
            "model transfer delay entered the measured compiler time");
        Check(Math.Abs(compiler.Weight - .05m) <= Precision &&
            Math.Abs(receipt.Lines.Sum(l => l.Weight) - 1) <= Precision &&
            Math.Abs(receipt.Lines.Sum(l => l.NormalizedSeconds) - rates.CpuSecondsPerItem) <= Precision,
            "microbatches, compilation or transfers inflated the normalized duration");

        decimal unit = rates.GlobalMultiplier * rates.CustomerFactor * rates.InferenceMultiplier *
            (rates.CpuSecondsPerItem * rates.CpuHourly) / 3600;
        decimal compute = .80m * rates.CpuMultiplier;
        decimal total = 0;
        foreach (var line in receipt.Lines)
        {
            if (leases[line.SubtaskId].ProviderUserId == _mixedOwner)
            {
                Check(Usd(line.ChargedUsd) == 0 && Usd(line.ProviderUsd) == 0, "private studio lease charged");
                continue;
            }
            Check(line.Engine == "cpu" && line.ActiveSeconds > 0 && line.RamBytes > 0 && line.VideoBytes == 0 &&
                line.Weight > 0 && Math.Abs(line.NormalizedSeconds - line.Weight * rates.CpuSecondsPerItem) <= Precision &&
                line.MemoryFactor >= compute && line.MemoryFactor <= compute + .20m * rates.RamMultiplier,
                "invalid CPU, active time, memory or useful-work contribution");
            decimal speed = line.ActiveSeconds < 0.000001m ? 0 : line.NormalizedSeconds / line.ActiveSeconds;
            decimal share = Math.Clamp(.75m + .10m * speed, .80m, .90m);
            decimal cost = unit * line.Weight * line.MemoryFactor;
            // Largest remainders can add at most one unit of the database scale to an individual line.
            decimal debit = Usd(line.ChargedUsd);
            Check(Math.Abs(speed - line.Speed) <= Precision && debit >= Floor(cost) && debit <= Floor(cost) + Precision &&
                Usd(line.ProviderUsd) == Floor(debit * share), "unexpected CPU debit or provider speed bonus");
            total += cost;
        }
        Check(Usd(receipt.ChargedUsd) == Floor(total), "the CPU charge includes work outside the metered stages");
    }

    private static void VerifyLedger(FinanceSummaryDto wallet, Guid taskId, FinanceLedgerEntryKind kind,
        IEnumerable<decimal> amounts)
    {
        var lines = amounts.ToArray();
        var expected = lines.Where(amount => amount > 0).Order().ToArray();
        decimal debit = kind == FinanceLedgerEntryKind.Debit ? expected.Sum() : 0;
        decimal credit = kind == FinanceLedgerEntryKind.Credit ? expected.Sum() : 0;
        // A two-way projection may leave one of the three workers entirely idle.
        Check((expected.Length > 0 || kind == FinanceLedgerEntryKind.Credit && lines.Length == 0) &&
            wallet.TotalDebits == debit && wallet.TotalCredits == credit &&
            wallet.Balance == OpeningBalance + credit - debit && wallet.ReservedUsd == 0 &&
            wallet.AvailableBalance == wallet.Balance && wallet.LedgerEntries.All(e => e.TaskId == taskId && e.Kind == kind) &&
            wallet.LedgerEntries.Select(e => e.Amount).Order().SequenceEqual(expected),
            $"the {kind} entries or final balance differ from the per-lease receipt");
    }
}
