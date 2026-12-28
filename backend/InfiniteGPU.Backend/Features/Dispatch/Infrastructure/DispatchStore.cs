using System.Data;
using System.Text.Json;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Data.Entities;
using InfiniteGPU.Backend.Features.Dispatch.Application;
using InfiniteGPU.Backend.Features.Dispatch.Domain;
using InfiniteGPU.Backend.Features.Inference.Application;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Backend.Features.Language.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Task = System.Threading.Tasks.Task;
using TaskState = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.Backend.Features.Dispatch.Infrastructure;

/// <summary>All writes share a scoped context with plan/training handlers and a single retryable transaction.</summary>
public sealed partial class DispatchStore(
    AppDbContext db, TimeProvider clock, IOptions<DispatchOptions> options, IOptions<LanguageOptions> sessions,
    RecentRoutes? routes = null, PipelineCheckpointHeaders? checkpointHeaders = null,
    IOptions<InferenceOptions>? inference = null, IOptionsMonitor<DispatchOptions>? currentDispatch = null)
{
    private readonly DispatchOptions _limits = options.Value;
    private readonly LanguageOptions _language = sessions.Value;
    private int MaxSessions => _language.MaxSessions;
    internal bool PhoneSharingEnabled => (currentDispatch?.CurrentValue ?? _limits).PhoneSharingEnabled;
    internal DateTime Now => clock.GetUtcNow().UtcDateTime;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal async Task<TResult?> AtomicAsync<TResult>(
        Func<CancellationToken, Task<TResult?>> run, CancellationToken ct, bool retryConflict = false) where TResult : class
    {
        if (db.ChangeTracker.HasChanges() || db.Database.CurrentTransaction is not null)
            throw new InvalidOperationException("Dispatch requires a clean scope with no pending transaction.");

        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            for (int attempt = 0; ; ++attempt)
            {
                await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
                try
                {
                    var result = await run(token);
                    if (result is null) return null;
                    await db.SaveChangesAsync(token);
                    await tx.CommitAsync(token);
                    return result;
                }
                catch (Exception ex) when (ex is ReservationConflictException or DbUpdateConcurrencyException)
                {
                    // A concurrent heartbeat can rotate the job version, or another identical submission
                    // can commit first. Only idempotent completion handlers may re-read once after rollback.
                    if (!retryConflict || attempt > 0) return null;
                }
                finally
                {
                    db.ChangeTracker.Clear();
                }
            }
        }, ct);
    }

    private static void Expect(int count, int required = 1)
    {
        if (count != required) throw new ReservationConflictException();
    }

    private sealed class ReservationConflictException : Exception;

    internal Task<LeaseSnapshot?> GetLeaseAsync(WorkerLease lease, CancellationToken ct) =>
        DispatchQueries.Lease(db, lease.LeaseId, lease.SubtaskId, lease.DeviceId, lease.ProviderId, lease.ConnectionId, ct);

    internal async Task<DispatchRow> LoadAsync(Guid id, CancellationToken ct)
    {
        var rows = await DispatchQueries.CollectAsync(DispatchQueries.ByIds(db, [id]), ct);
        return rows.Single();
    }

    private void Append(Guid subtaskId, string eventType, string message, DateTime now, object? metadata = null) =>
        db.SubtaskTimelineEvents.Add(new SubtaskTimelineEvent
        {
            SubtaskId = subtaskId,
            EventType = eventType,
            Message = message,
            CreatedAtUtc = now,
            MetadataJson = metadata is null ? null : JsonSerializer.Serialize(metadata, Json)
        });

    // Parent rows are the synchronization point for siblings. Hold the X lock through dependent releases
    // and financial settlement so simultaneous worker completions cannot both create an aggregator.
    private async Task LockParentsAsync(Guid[] taskIds, DateTime now, CancellationToken ct) =>
        Expect(await db.Tasks
            .Where(t => taskIds.Contains(t.Id) && t.Status != TaskState.Failed && t.Status != TaskState.Completed)
            .ExecuteUpdateAsync(setters => setters.SetProperty(t => t.UpdatedAt, now), ct), taskIds.Length);

    private IQueryable<ExecutionLease> CurrentLease(WorkerLease lease, DateTime now) =>
        db.ExecutionLeases.Where(DispatchQueries.SupportsGraph)
            .Where(l => l.Id == lease.LeaseId && l.SubtaskId == lease.SubtaskId &&
            l.DeviceId == lease.DeviceId && l.ProviderUserId == lease.ProviderId &&
            l.ReleasedAtUtc == null && l.ExpiresAtUtc > now &&
            (l.Subtask.Task.RegionExpiresAtUtc == null || l.Subtask.Task.RegionExpiresAtUtc > now) &&
            l.Device.ProviderUserId == lease.ProviderId && l.Device.IsConnected && l.Device.Provider.IsActive &&
            (lease.ConnectionId == null || l.Device.LastConnectionId == lease.ConnectionId) &&
            l.Subtask.DeviceId == lease.DeviceId && l.Subtask.AssignedProviderId == lease.ProviderId &&
            (l.Subtask.Task.Mixed || l.Subtask.Task.Personal == (l.Subtask.Task.UserId == lease.ProviderId)) &&
            l.Subtask.Task.User.IsActive && l.Subtask.Task.Status != TaskState.Failed &&
            l.Subtask.Task.Status != TaskState.Completed &&
            (l.Subtask.Status == SubtaskStatus.Executing || l.Subtask.Status == SubtaskStatus.Assigned));

    private IQueryable<Subtask> CurrentSubtask(WorkerLease lease) =>
        db.Subtasks.Where(s => s.Id == lease.SubtaskId && s.AssignedProviderId == lease.ProviderId &&
            s.DeviceId == lease.DeviceId &&
            (s.Status == SubtaskStatus.Executing || s.Status == SubtaskStatus.Assigned));

    private async Task ReleaseAsync(WorkerLease lease, DateTime now, CancellationToken ct, PhaseLease? phase = null)
    {
        var current = CurrentLease(lease, now);
        // A provider can refresh its measurements on the same connection, even in
        // the same clock tick. Commit only against the snapshot checked for this
        // phase. A concurrent refresh retries completion with fresh evidence.
        if (phase != null)
            current = current.Where(l => EF.Functions.Collate(l.Device.HardwareCapabilitiesJson!,
                "Latin1_General_100_BIN2") == phase.Hardware);
        Expect(await current.ExecuteUpdateAsync(setters => setters.SetProperty(l => l.ReleasedAtUtc, now), ct));
    }
}
