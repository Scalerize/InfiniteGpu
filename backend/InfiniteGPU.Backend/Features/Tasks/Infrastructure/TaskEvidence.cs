using System.Text.Json;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Tasks.Application;
using Microsoft.EntityFrameworkCore;
using State = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.Backend.Features.Tasks.Infrastructure;

/// <summary>Project only dependency metadata and financial counters. No device IDs or prompts leave this query.</summary>
internal sealed class TaskEvidence(AppDbContext db, RunContext scope)
{
    private sealed record Header(State Status, Guid? TemplateId, int? Version, bool Synthetic, string? Price,
        decimal Maximum, decimal? Charged, int Items);
    private sealed record Node(Guid Id, Guid? Device, Guid? Next, SubtaskStatus Status, int Progress, string? Event,
        int Shard, int Shards, int Attempt, int? Stage, int? Level, string? Parents, string Spec, double? Duration, decimal Debit);
    private sealed record Amount(Guid SubtaskId, string? Receipt, string? Metrics, decimal Debit, decimal Credit, bool OwnDevice);
    private sealed record Position(string Phase, int Level, int? First, int? Last, int? Round);

    private static readonly Func<AppDbContext, string, Guid, Guid?, CancellationToken, Task<Header?>> Summary =
        EF.CompileAsyncQuery((AppDbContext d, string user, Guid id, Guid? key, CancellationToken ct) =>
            d.Tasks.Where(t => t.Id == id && t.UserId == user && t.User.IsActive && (key == null || t.BillingKeyId == key))
                .Select(t => new Header(t.Status, t.TemplateId, t.TemplateVersion, t.Synthetic, t.PricingJson, t.EstimatedCost,
                    t.PricingJson != null ? t.ChargedUsd :
                        t.Withdrawals.Where(w => w.Status == Data.Entities.WithdrawalStatus.Settled).Sum(w => w.Amount),
                    t.Items.Count())).SingleOrDefault());

    private static readonly Func<AppDbContext, string, Guid, Guid?, IAsyncEnumerable<Node>> Graph =
        EF.CompileAsyncQuery((AppDbContext d, string user, Guid id, Guid? key) =>
            d.Subtasks.IgnoreQueryFilters().Where(s => s.TaskId == id && s.Task.UserId == user && s.Task.User.IsActive &&
                    (key == null || s.Task.BillingKeyId == key))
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
                    s.ShardIndex, s.ShardCount, s.PriorAttempts, (int?)s.ExecutionStage!.Index,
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
                details?.Speed, details?.Factor, details?.Weight, FrozenPrice.Usd(r.Debit), FrozenPrice.Usd(r.Credit), r.OwnDevice);
        }).ToArray();
        return new TaskReceiptDto(id, task.Status, task.TemplateId, task.Version, task.Synthetic, price?.Unit,
            price?.Profile, price?.Rates.Version, Math.Max(1, task.Items), FrozenPrice.Usd(task.Maximum),
            FrozenPrice.Usd(terminal ? 0m : task.Maximum), FrozenPrice.Usd(paid), FrozenPrice.Usd(credits),
            FrozenPrice.Usd(paid - credits), false, lines,
            price?.TrainingSource == null ? null : price.Limit,
            task.Status != State.Completed || price?.TrainingSource == null ? null :
                price.TrainingSource == "language" ? lines.Sum(l => l.InputUnits ?? 0) : price.Limit);
    }

    private static Position Locate(Node row)
    {
        try
        {
            using var doc = JsonDocument.Parse(row.Spec);
            var spec = doc.RootElement;
            var phase = spec.TryGetProperty("runMode", out var mode) ? mode.GetString() ?? "inference" : "inference";
            if (phase == "language-stage" && spec.TryGetProperty("language", out var language))
            {
                int first = language.GetProperty("firstLayer").GetInt32();
                return new Position(phase, row.Shard, first + 1, first + language.GetProperty("layerCount").GetInt32(), null);
            }
            if (spec.TryGetProperty("trainingRound", out var round) && round.ValueKind == JsonValueKind.Object &&
                round.TryGetProperty("index", out var number) && number.TryGetInt32(out int index))
                return new Position(phase, 2 * index + (row.Shard < 0 ? 1 : 0), null, null, index);
            return new Position(phase, row.Level.HasValue ? row.Level.Value + 1 : 0, null, null, null);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            return new Position("inference", 0, null, null, null);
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
        var attempts = rows.Where(r => r.Next != null).ToDictionary(r => r.Next!.Value, r => r.Id);
        var active = rows.Where(r => r.Next == null).ToArray();
        var stages = active.Where(r => r.Stage != null).ToLookup(r => (r.Stage, r.Shard));
        var levels = active.ToLookup(r => positions[r.Id].Level);
        IEnumerable<Guid> Parents(Node row, Position pos)
        {
            if (attempts.TryGetValue(row.Id, out var previous)) return [previous];
            if (pos.Level <= 0) return [];
            if (row.Stage != null)
            {
                var parents = JsonSerializer.Deserialize<int[]>(row.Parents ?? "[]") ?? [];
                if (parents.Length > 0) return parents.SelectMany(p => stages[(p, row.Shard)]).Select(p => p.Id);
                return levels[0].Where(r => positions[r.Id].Phase == "compile").Select(r => r.Id);
            }
            return levels[pos.Level - 1].Select(r => r.Id);
        }
        var nodes = rows.OrderBy(r => positions[r.Id].Level).ThenBy(r => r.Stage).ThenBy(r => r.Shard)
            .ThenBy(r => r.Attempt).ThenBy(r => r.Id).Select(row =>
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
                    FrozenPrice.Usd(row.Debit), incident);
            }).ToArray();
        return new TaskTopologyDto(id, task.Status, task.Synthetic, pcs.Count, nodes);
    }
}
