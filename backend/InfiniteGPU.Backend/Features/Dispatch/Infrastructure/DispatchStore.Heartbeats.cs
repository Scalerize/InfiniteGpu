using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Backend.Features.Dispatch.Application;
using InfiniteGPU.Backend.Features.Dispatch.Domain;
using InfiniteGPU.Backend.Features.Language.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace InfiniteGPU.Backend.Features.Dispatch.Infrastructure;

public sealed partial class DispatchStore
{
    internal async Task<ProgressUpdate?> RenewAsync(WorkerLease lease, int? progress,
        ExecutionEnvironmentUpdate? environment, CancellationToken ct)
    {
        if (!lease.IsValid || progress is < 0 or > 100 ||
            environment?.WorkerType?.Length > 128 || environment?.BackendType?.Length > 128 ||
            environment?.AdditionalMetadata is { Count: > 32 } ||
            environment is not null && JsonSerializer.SerializeToUtf8Bytes(environment, Json).Length > 4096)
            return null;
        var now = Now;
        var due = now.AddSeconds(_limits.LeaseSeconds);
        Expect(await CurrentLease(lease, now)
            .ExecuteUpdateAsync(setters => setters.SetProperty(l => l.ExpiresAtUtc, due), ct));
        var job = await DispatchQueries.Heartbeat(db, lease.SubtaskId, lease.ProviderId, lease.DeviceId, ct);
        if (job is null) return null;
        // The narrow projection returns metadata only for an unmarked old
        // archive. Refusal rolls the lease update back with this transaction.
        if (job.ExecutionSpecJson.Length != 0)
        {
            if (!LanguageStore.LegacyReaderAccepts(job.ExecutionSpecJson)) return null;
            job.ExecutionSpecJson = "";
        }

        var percentage = Math.Max(job.Progress, Math.Min(99, progress ?? 0));
        var changed = job.Status == SubtaskStatus.Assigned || percentage != job.Progress || environment is not null;
        job.Progress = percentage;
        job.StartedAt ??= now;
        job.NextHeartbeatDueAtUtc = due;
        job.LastHeartbeatAtUtc = now;
        job.LastCommandAtUtc = now;
        job.Status = SubtaskStatus.Executing;

        // A liveness ping that carries no new progress neither emits a UI event nor grows the timeline.
        if (changed)
        {
            var state = ReadState(job.ExecutionStateJson);
            state["phase"] = "executing";
            state["message"] = $"Executing ({percentage}%)";
            if (environment is not null)
            {
                if (environment.OnnxModelReady is not null) state["onnxModelReady"] = environment.OnnxModelReady;
                if (environment.WebGpuPreferred is not null) state["webGpuPreferred"] = environment.WebGpuPreferred;
                state["extendedMetadata"] = JsonSerializer.SerializeToNode(environment, Json);
            }
            job.ExecutionStateJson = state.ToJsonString();
            Append(job.Id, environment is null ? "progress" : "environment", "Execution updated",
                now, new { progress = percentage });
        }

        Expect(await CurrentSubtask(lease).Where(s => s.RowVersion == job.RowVersion)
            .ExecuteUpdateAsync(setters =>
            {
                setters.SetProperty(s => s.NextHeartbeatDueAtUtc, due)
                    .SetProperty(s => s.LastHeartbeatAtUtc, now)
                    .SetProperty(s => s.LastCommandAtUtc, now);
                if (changed)
                    setters.SetProperty(s => s.Status, SubtaskStatus.Executing)
                        .SetProperty(s => s.StartedAt, job.StartedAt)
                        .SetProperty(s => s.Progress, percentage)
                        .SetProperty(s => s.ExecutionStateJson, job.ExecutionStateJson);
            }, ct));
        // A renewed SQL rowversion differs from the snapshot. Never publish a stale concurrency token.
        job.RowVersion = [];
        return new ProgressUpdate(job, changed);
    }

    private static JsonObject ReadState(string? json)
    {
        if (string.IsNullOrEmpty(json)) return new();
        try { return JsonNode.Parse(json) as JsonObject ?? new(); }
        catch (JsonException) { return new(); }
    }
}
