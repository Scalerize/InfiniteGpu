using System.Text.Json;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Tasks.Application;
using InfiniteGPU.Compute.Planning;
using Microsoft.EntityFrameworkCore;
using State = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.Backend.Features.Tasks.Infrastructure;

/// <summary>Project only dependency metadata and financial counters. No device IDs or prompts leave this query.</summary>
internal sealed partial class TaskEvidence(AppDbContext db, RunContext scope)
{
    private sealed record Header(State Status, Guid? TemplateId, int? Version, bool Synthetic, string? Price,
        decimal Maximum, decimal? Charged, int Items);
    private sealed record Node(Guid Id, Guid? Device, Guid? Next, SubtaskStatus Status, int Progress, string? Event,
        Guid? Group, int Shard, int Shards, int Attempt, int? Stage, int? Level, string? Parents,
        string Spec, double? Duration, decimal Debit);
    private sealed record Amount(Guid SubtaskId, string? Receipt, string? Metrics, decimal Debit, decimal Credit, bool OwnDevice);
    private readonly record struct Position(string Phase, int Level, int? First, int? Last, int? Round,
        DecoderNodeDto? Decoder = null, string? RegionPhase = null);

    // Discard the model, dataset and placement hints when reading a stored execution spec.
    private sealed record Description(string? RunMode, LayerInfo? Language, DecoderJob? Job, Round? TrainingRound,
        string? RegionPhase);
    private sealed record Round(int? Index);
    private sealed record LayerInfo(int FirstLayer, int LayerCount);
    private sealed record DecoderJob(Weights? Workload, LayerRange[]? Layers);
    private sealed record Weights(bool StreamWeights, bool PhaseWeights, bool SliceWeightRows);

    private static readonly Func<AppDbContext, string, Guid, Guid?, CancellationToken, Task<Header?>> Summary =
        EF.CompileAsyncQuery((AppDbContext d, string user, Guid id, Guid? key, CancellationToken ct) =>
            d.Tasks.Where(t => t.Id == id && t.UserId == user && t.User.IsActive && (key == null || t.BillingKeyId == key))
                .Select(t => new Header(t.Status, t.TemplateId, t.TemplateVersion, t.Synthetic, t.PricingJson, t.EstimatedCost,
                    t.PricingJson != null ? t.ChargedUsd :
                        t.Withdrawals.Where(w => w.Status == Data.Entities.WithdrawalStatus.Settled).Sum(w => w.Amount),
                    t.Items.Count())).SingleOrDefault());

    private static readonly Func<AppDbContext, string, Guid, Guid?, IAsyncEnumerable<Node>> Graph =
        EF.CompileAsyncQuery((AppDbContext d, string user, Guid id, Guid? key) =>
            d.Subtasks.TagWith("TaskEvidence.Graph").IgnoreQueryFilters()
                .Where(s => s.TaskId == id && s.Task.UserId == user && s.Task.User.IsActive &&
                    (key == null || s.Task.BillingKeyId == key) &&
                    // WorkPage also omits never-granted ranks folded into a new placement.
                    (s.ReplacedById == null || s.Status != SubtaskStatus.Pending))
                .OrderBy(s => s.CreatedAt).ThenBy(s => s.ShardIndex).ThenBy(s => s.Id)
                .Select(s => new Node(s.Id, s.DeviceId ?? (s.Status == SubtaskStatus.Failed
                        ? s.ExecutionLeases.Where(l => l.ReleasedAtUtc != null)
                            .OrderByDescending(l => l.AcquiredAtUtc).ThenByDescending(l => l.ReleasedAtUtc).ThenByDescending(l => l.Id)
                            .Select(l => (Guid?)l.DeviceId).FirstOrDefault() : null),
                    s.ReplacedById, s.Status, s.Progress,
                    s.Status == SubtaskStatus.Failed ? s.TimelineEvents
                        .Where(e => e.EventType == "failure" || e.EventType == "replaced" ||
                            e.EventType == "interrupted" || e.EventType == "cancellation")
                        .OrderByDescending(e => e.CreatedAtUtc).ThenByDescending(e => e.Id)
                        .Select(e => e.EventType).FirstOrDefault() : null,
                    s.BatchGroupId, s.ShardIndex, s.ShardCount, s.PriorAttempts, (int?)s.ExecutionStage!.Index,
                    (int?)s.ExecutionStage.TopologyLevel, s.ExecutionStage.PredecessorIndicesJson,
                    s.ExecutionSpecJson, s.DurationSeconds,
                    s.Withdrawals.Where(w => w.Status == Data.Entities.WithdrawalStatus.Settled).Sum(w => w.Amount))));

    private static readonly Func<AppDbContext, string, Guid, Guid?, IAsyncEnumerable<Amount>> Receipt =
        EF.CompileAsyncQuery((AppDbContext d, string user, Guid id, Guid? key) =>
            d.Subtasks.Where(s => s.TaskId == id && s.Task.UserId == user && s.Task.User.IsActive &&
                    (key == null || s.Task.BillingKeyId == key) && s.Status == SubtaskStatus.Completed)
                .OrderBy(s => s.CreatedAt).ThenBy(s => s.ShardIndex).ThenBy(s => s.Id)
                .Select(s => new Amount(s.Id, s.ReceiptJson, s.MeterJson,
                    s.Withdrawals.Where(w => w.Status == Data.Entities.WithdrawalStatus.Settled).Sum(w => w.Amount),
                    s.CostUsd ?? 0, s.AssignedProviderId == user)));

    internal async Task<TaskReceiptDto?> ReceiptAsync(string owner, Guid id, CancellationToken ct)
    {
        var task = await Summary(db, owner, id, scope.KeyId, ct);
        if (task == null) return null;
        var rows = await Receipt(db, owner, id, scope.KeyId).ToArrayAsync(ct);
        var price = task.Price == null ? null : FrozenPrice.Restore(task.Price);
        var paid = task.Charged ?? 0;
        var credits = rows.Sum(r => r.Credit);
        var terminal = task.Status is State.Failed or State.Completed;
        var lines = rows.Select(r =>
        {
            var details = r.Receipt == null ? null : JsonSerializer.Deserialize<Line>(r.Receipt, JsonSerializerOptions.Web);
            var measured = r.Metrics == null ? null : JsonSerializer.Deserialize<Meter>(r.Metrics);
            return new ReceiptLineDto(r.SubtaskId, measured?.Engine, measured?.Phase, measured?.Input, measured?.Output,
                measured?.RamBytes, measured?.VideoBytes, measured?.ActiveSeconds, details?.NormalizedSeconds,
                details?.Speed, details?.Factor, details?.Weight, FrozenPrice.Usd(r.Debit), FrozenPrice.Usd(r.Credit), r.OwnDevice)
                { PortableProfile = measured?.PortableProfile, RegionPhase = measured?.RegionPhase };
        }).ToArray();
        return new TaskReceiptDto(id, task.Status, task.TemplateId, task.Version, task.Synthetic, price?.Unit,
            price?.Profile, price?.Rates.Version, Math.Max(1, task.Items), FrozenPrice.Usd(task.Maximum),
            FrozenPrice.Usd(terminal ? 0m : task.Maximum), FrozenPrice.Usd(paid), FrozenPrice.Usd(credits),
            FrozenPrice.Usd(paid - credits), false, lines,
            price?.TrainingSource == null ? null : price.Limit,
            task.Status != State.Completed || price?.TrainingSource == null ? null :
                price.TrainingSource == "language" ? lines.Sum(l => l.InputUnits ?? 0) : price.Limit);
    }

    private static DecoderNodeDto? Decoder(DecoderJob? job, int shard, LayerInfo layer)
    {
        var weights = job?.Workload;
        var slice = job?.Layers is { } ranges && (uint)shard < (uint)ranges.Length &&
            ranges[shard].Start == layer.FirstLayer && ranges[shard].Count == layer.LayerCount
            ? ranges[shard].Slice : null;
        if (slice is not { Count: > 1, Index: >= 0 } || slice.Index >= slice.Count) slice = null;
        if (slice == null && weights is not ({ StreamWeights: true } or { PhaseWeights: true } or { SliceWeightRows: true }))
            return null;
        return new(weights?.StreamWeights == true, weights?.PhaseWeights == true, weights?.SliceWeightRows == true,
            slice?.Index + 1, slice?.Count, slice?.Heads > 0 ? slice.Heads : null,
            slice?.Neurons > 0 ? slice.Neurons : null, slice?.TokenCount > 0 ? slice.TokenCount : null);
    }

    private static Position Locate(Node row)
    {
        try
        {
            var spec = JsonSerializer.Deserialize<Description>(row.Spec, JsonSerializerOptions.Web);
            var phase = spec?.RunMode ?? "inference";
            if (phase == "language-stage" && spec?.Language is { FirstLayer: >= 0, LayerCount: > 0 } layer &&
                layer.FirstLayer <= int.MaxValue - layer.LayerCount)
                return new Position(phase, 0, layer.FirstLayer + 1, layer.FirstLayer + layer.LayerCount,
                    null, Decoder(spec.Job, row.Shard, layer));
            if (spec?.TrainingRound?.Index is int index)
                return new Position(phase, 2 * index + (row.Shard < 0 ? 1 : 0), null, null, index);
            return new Position(phase, row.Level.HasValue ? row.Level.Value + 1 : 0, null, null, null,
                RegionPhase: spec?.RegionPhase);
        }
        catch (JsonException)
        {
            return new Position("inference", 0, null, null, null);
        }
    }

    private static void PlaceDecoders(Node[] rows, Dictionary<Guid, Position> positions)
    {
        // A whole decoder can occupy one stage of a larger media plan. Only distinct
        // layer ranges add depth. Retries and parallel reductions keep the same level.
        bool embedded = false;
        foreach (var group in rows.Where(r => positions[r.Id].First.HasValue).GroupBy(r => r.Stage))
        {
            embedded |= group.Key.HasValue;
            int depth = 0;
            foreach (var range in group.GroupBy(r => (positions[r.Id].First, positions[r.Id].Last)).OrderBy(g => g.Key))
            {
                foreach (var row in range) positions[row.Id] = positions[row.Id] with { Level = depth };
                depth++;
            }
        }
        if (!embedded) return;
        int offset = rows.Any(r => positions[r.Id].Phase == "compile") ? 1 : 0;
        foreach (var level in rows.Where(r => r.Level.HasValue).GroupBy(r => r.Level!.Value).OrderBy(g => g.Key))
        {
            int extra = 0;
            foreach (var row in level)
            {
                var pos = positions[row.Id];
                int depth = pos.First.HasValue ? pos.Level : 0;
                positions[row.Id] = pos with { Level = level.Key + offset + depth };
                extra = Math.Max(extra, depth);
            }
            offset += extra;
        }
    }

    internal async Task<TaskTopologyDto?> TopologyAsync(string owner, Guid id, CancellationToken ct)
    {
        var task = await Summary(db, owner, id, scope.KeyId, ct);
        if (task == null) return null;
        var rows = await Graph(db, owner, id, scope.KeyId).ToArrayAsync(ct);
        // Alias only within this run. Reuse an alias if a PC executes another logical stage.
        var pcs = rows.Where(r => r.Device.HasValue).Select(r => r.Device!.Value).Distinct()
            .Select((device, index) => (device, index)).ToDictionary(x => x.device, x => $"PC {x.index + 1:00}");
        var positions = rows.ToDictionary(r => r.Id, Locate);
        PlaceDecoders(rows, positions);
        var training = PlaceCaptured(rows, positions);
        var ordered = rows.OrderBy(r => positions[r.Id].Level).ThenBy(r => r.Stage).ThenBy(r => r.Shard)
            .ThenBy(r => r.Attempt).ThenBy(r => r.Id).ToArray();
        // A lost direct input can restart both its producer and downstream branches
        // at the producer. Only the same stage and shard constitute a retry edge.
        var attempts = ordered.Where(r => r.Next.HasValue).ToLookup(r => (r.Next!.Value, r.Stage, r.Shard));
        var active = ordered.Where(r => r.Next == null).ToArray();
        var stages = active.Where(r => r.Stage != null).ToLookup(r => (r.Stage, r.Shard));
        var levels = active.ToLookup(r => positions[r.Id].Level);
        var decoders = active.Where(r => positions[r.Id].First.HasValue).ToLookup(r => (r.Stage, positions[r.Id].Level));
        var exits = new Dictionary<int, IEnumerable<Node>>();
        foreach (var group in decoders)
            if (group.Key.Stage is int stage) exits[stage] = group;
        var producers = active.Where(r => r.Stage.HasValue).ToLookup(r => r.Stage!.Value);
        IEnumerable<Node> Sources(int stage, Node row, Position pos)
        {
            if (row.Next is Guid restart && attempts.Contains((restart, stage, row.Shard)))
                return attempts[(restart, stage, row.Shard)];
            // A codec starts after the whole predictor group. Conversely every decoder
            // member waits for all the encoder windows, regardless of its rank number.
            if (exits.TryGetValue(stage, out var output)) return output;
            return pos.First.HasValue ? producers[stage] : stages[(stage, row.Shard)];
        }
        IEnumerable<Guid> Parents(Node row, Position pos)
        {
            var retry = (row.Id, row.Stage, row.Shard);
            if (attempts.Contains(retry)) return attempts[retry].Select(r => r.Id);
            if (training.TryGetValue(row.Id, out var gradientInputs)) return gradientInputs;
            if (pos.Level <= 0) return [];
            var prior = (row.Stage, pos.Level - 1);
            if (pos.First.HasValue && decoders.Contains(prior)) return decoders[prior].Select(r => r.Id);
            if (row.Stage != null)
            {
                var parents = JsonSerializer.Deserialize<int[]>(row.Parents ?? "[]") ?? [];
                if (parents.Length > 0) return parents.SelectMany(p => Sources(p, row, pos)).Select(p => p.Id);
                return levels[0].Where(r => positions[r.Id].Phase == "compile").Select(r => r.Id);
            }
            return levels[pos.Level - 1].Select(r => r.Id);
        }
        var nodes = ordered.Select(row =>
        {
            var pos = positions[row.Id];
            ExecutionIncident? incident = row.Event switch
            {
                "failure" or "replaced" => ExecutionIncident.Error,
                "interrupted" => ExecutionIncident.Interrupted,
                "cancellation" => ExecutionIncident.Cancelled,
                _ when row.Status == SubtaskStatus.Failed => ExecutionIncident.Stopped,
                _ => null
            };
            return new ExecutionNodeDto(row.Id, row.Device is Guid device ? pcs[device] : null, row.Status,
                row.Progress, pos.Phase, pos.Level, pos.First, pos.Last, pos.Round, row.Stage, row.Shard, row.Shards,
                row.Next, row.Attempt + 1, Parents(row, pos).Distinct().ToArray(), row.Duration,
                FrozenPrice.Usd(row.Debit), incident, pos.Decoder, pos.RegionPhase);
        }).ToArray();
        return new TaskTopologyDto(id, task.Status, task.Synthetic, pcs.Count, nodes);
    }
}
