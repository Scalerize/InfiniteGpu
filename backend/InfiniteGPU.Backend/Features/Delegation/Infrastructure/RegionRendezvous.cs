using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Dispatch;
using InfiniteGPU.Backend.Features.Dispatch.Application;
using InfiniteGPU.Backend.Features.Dispatch.Domain;
using InfiniteGPU.Backend.Features.Dispatch.Infrastructure;
using InfiniteGPU.Compute.Transport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Delegation.Infrastructure;

/// <summary>Short-lived SDP only. Credentials and file addresses never enter signaling.
/// A different host, an expired offer or a refused lease all leave the storage path untouched.</summary>
public sealed class RegionRendezvous(TimeProvider clock, IOptionsMonitor<DispatchOptions> policy)
{
    private sealed class Slot(string owner, string connection, Guid quote, string offer, DateTimeOffset expires,
        CancellationToken disconnected)
    {
        internal readonly string Owner = owner;
        internal readonly string Connection = connection;
        internal readonly Guid Quote = quote;
        internal readonly string Offer = offer;
        internal readonly CancellationTokenSource Lifetime = CancellationTokenSource.CreateLinkedTokenSource(disconnected);
        internal bool Expired(TimeProvider time) => Lifetime.IsCancellationRequested || time.GetUtcNow() >= expires;
        internal readonly TaskCompletionSource<string?> Answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Guid Lease;
        internal WorkerConnection? Worker;
        internal bool Waiting;
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, Slot> _slots = [];
    private const int MaximumSlots = 128;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(20);

    private static readonly Func<AppDbContext, Guid, string, DateTime, CancellationToken, Task<bool>> OpenQuote =
        EF.CompileAsyncQuery((AppDbContext context, Guid id, string owner, DateTime now, CancellationToken ct) =>
            context.RegionSessions.TagWith("Direct.Quote").Any(s => s.Id == id && s.UserId == owner &&
                s.ClosedAtUtc == null && s.ExpiresAtUtc > now && s.Sequence < s.MaxCalls));

    private static readonly Func<AppDbContext, Guid, Guid, Guid, string, Guid, string, string, DateTime,
        CancellationToken, Task<bool>> Active =
        EF.CompileAsyncQuery((AppDbContext context, Guid quote, Guid task, Guid lease, string owner,
            Guid device, string provider, string connection, DateTime now, CancellationToken ct) =>
            context.ExecutionLeases.TagWith("Direct.Lease").Where(DispatchQueries.SupportsGraph).Any(l =>
                l.Id == lease && l.DeviceId == device && l.ProviderUserId == provider &&
                l.Device.LastConnectionId == connection && l.Device.IsConnected && l.Device.Provider.IsActive &&
                // A new registration may continue a CPU job through storage. Its direct consent
                // must never grant an out-of-band channel to the preceding registration's lease.
                l.Device.ProviderUserId == provider && l.Device.LastConnectedAtUtc <= l.AcquiredAtUtc &&
                (!l.Device.PersonalOnly || provider == owner) &&
                (l.Subtask.Task.Mixed || l.Subtask.Task.Personal == (provider == owner)) &&
                l.Device.HardwareCapabilitiesJson!.Contains(WorkerEngines.DirectRegions) &&
                l.Subtask.ExecutionSpecJson != null &&
                l.Subtask.ExecutionSpecJson.Contains(WorkerEngines.PortableMarker) &&
                l.ReleasedAtUtc == null && l.ExpiresAtUtc > now && l.Subtask.DeviceId == device &&
                l.Subtask.AssignedProviderId == provider && l.Subtask.Status == SubtaskStatus.Executing &&
                l.Subtask.TaskId == task && l.Subtask.Task.UserId == owner && l.Subtask.Task.User.IsActive &&
                l.Subtask.Task.Status == InfiniteGPU.Contracts.Models.TaskStatus.InProgress &&
                l.Subtask.Task.RegionExpiresAtUtc > now &&
                context.RegionSessions.Any(s => s.Id == quote && s.LastTaskId == task && s.UserId == owner &&
                    s.ExpiresAtUtc > now && s.ClosedAtUtc == null)));

    internal async Task<bool> OpenAsync(AppDbContext db, string owner, string connection, Guid quote, Guid task,
        string offer, CancellationToken disconnected)
    {
        if (!policy.CurrentValue.PhoneSharingEnabled || task == Guid.Empty || quote == Guid.Empty ||
            !DirectPacket.ValidRegionDescription(offer) ||
            !await OpenQuote(db, quote, owner, clock.GetUtcNow().UtcDateTime, disconnected)) return false;
        lock (_gate)
        {
            if (disconnected.IsCancellationRequested || _slots.Count >= MaximumSlots || _slots.ContainsKey(task) ||
                _slots.Values.Any(s => s.Quote == quote || s.Connection == connection) ||
                _slots.Values.Count(s => s.Owner == owner) >= 4) return false;
            var slot = new Slot(owner, connection, quote, offer, clock.GetUtcNow() + Deadline, disconnected);
            _slots.Add(task, slot);
            _ = ExpireAsync(task, slot);
        }
        return true;
    }

    private async Task ExpireAsync(Guid task, Slot slot)
    {
        try { await Task.Delay(Deadline, clock, slot.Lifetime.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (slot.Lifetime.IsCancellationRequested) { }
        Remove(task, slot);
    }

    private void Remove(Guid task, Slot slot)
    {
        lock (_gate)
        {
            if (_slots.GetValueOrDefault(task) != slot) return;
            _slots.Remove(task);
        }
        slot.Answer.TrySetResult(null);
        // An early reply or a cancelled waiter must release the timer and disconnect callback too.
        slot.Lifetime.Cancel();
        slot.Lifetime.Dispose();
    }

    internal async Task<string?> WaitAsync(AppDbContext db, string owner, string connection, Guid task, CancellationToken ct)
    {
        Slot slot;
        lock (_gate)
        {
            if (!_slots.TryGetValue(task, out slot!) || slot.Owner != owner || slot.Connection != connection ||
                slot.Waiting) return null;
            slot.Waiting = true;
        }
        try
        {
            if (slot.Expired(clock)) return null;
            string? answer = await slot.Answer.Task.WaitAsync(ct).ConfigureAwait(false);
            // A completed answer can outlive the worker, the grant or the sender's paused connection.
            if (answer == null || slot.Worker is not { } worker ||
                !await AuthorizedAsync(db, task, slot, worker, slot.Lease, ct)) return null;
            lock (_gate)
                return _slots.GetValueOrDefault(task) == slot && !slot.Expired(clock) && !ct.IsCancellationRequested
                    ? answer : null;
        }
        finally { Remove(task, slot); }
    }

    private async Task<bool> AuthorizedAsync(AppDbContext db, Guid task, Slot slot, WorkerConnection worker,
        Guid lease, CancellationToken ct) =>
        !slot.Expired(clock) && Allowed(worker) &&
        await Active(db, slot.Quote, task, lease, slot.Owner, worker.Id, worker.ProviderId, worker.ConnectionId,
            clock.GetUtcNow().UtcDateTime, ct) && !ct.IsCancellationRequested && Allowed(worker);

    private bool Allowed(WorkerConnection worker) =>
        policy.CurrentValue.PhoneSharingEnabled &&
        worker.Capabilities is { DirectRegions: true, DeviceKind: ClientDeviceKind.Phone, Engines.PortableRegions: true } &&
        LiveWorkers.IsCurrent(worker);

    internal async Task<string?> ClaimAsync(AppDbContext db, WorkerConnection worker, Guid task, Guid lease,
        CancellationToken ct)
    {
        if (lease == Guid.Empty) return null;
        Slot slot;
        lock (_gate)
            if (!_slots.TryGetValue(task, out slot!) || slot.Lease != Guid.Empty)
                return null;
        if (!await AuthorizedAsync(db, task, slot, worker, lease, ct)) return null;
        lock (_gate)
        {
            if (_slots.GetValueOrDefault(task) != slot || slot.Lease != Guid.Empty || slot.Expired(clock))
                return null;
            slot.Lease = lease;
            slot.Worker = worker;
            return slot.Offer;
        }
    }

    internal async Task<bool> AnswerAsync(AppDbContext db, WorkerConnection worker, Guid task, Guid lease,
        string answer, CancellationToken ct)
    {
        if (lease == Guid.Empty || !DirectPacket.ValidRegionDescription(answer)) return false;
        Slot slot;
        lock (_gate)
            if (!_slots.TryGetValue(task, out slot!) || slot.Worker != worker || slot.Lease != lease ||
                slot.Answer.Task.IsCompleted) return false;
        if (!await AuthorizedAsync(db, task, slot, worker, lease, ct)) return false;
        lock (_gate)
            return _slots.GetValueOrDefault(task) == slot && !slot.Expired(clock) &&
                slot.Answer.TrySetResult(answer);
    }
}
