namespace InfiniteGPU.Backend.Features.Dispatch.Application;

internal static partial class LiveWorkers
{
    // At most one retained grant per connected device. The owner and socket come
    // from the authenticated assignment. A retry or a new task supersedes the grant.
    internal sealed record RegionRecipient(string Owner, string Connection, RegionReleaseDto Grant);
    private static readonly Dictionary<Guid, RegionRecipient> ByDevice = [];
    private static readonly Dictionary<Guid, HashSet<Guid>> ByScope = [];
    private static DateTimeOffset _nextExpiry = DateTimeOffset.MaxValue;

    private static void ForgetRegion(Guid device)
    {
        if (!ByDevice.Remove(device, out var item)) return;
        var devices = ByScope[item.Grant.Scope];
        devices.Remove(device);
        if (devices.Count == 0) ByScope.Remove(item.Grant.Scope);
    }

    internal static void TrackRegion(string owner, string connection, ExecutionRequestedDto payload)
    {
        if (payload.Subtask.DeviceId is not Guid device) return;
        lock (Gate)
        {
            if (!Connections.TryGetValue(device, out var worker) || worker.ConnectionId != connection ||
                worker.ProviderId != payload.ProviderUserId || payload.Subtask.AssignedProviderId != worker.ProviderId)
                return;
            ForgetRegion(device);
            if (worker.Capabilities is not { RegionRelease: true, DeviceKind: ClientDeviceKind.Desktop } ||
                payload.Subtask.ExecutionSpec?.RegionReuse is not { } metadata || metadata.Scope == Guid.Empty ||
                metadata.ExpiresAtUtc <= DateTimeOffset.UtcNow || payload.LeaseId == Guid.Empty)
                return;
            var grant = new RegionReleaseDto(metadata.Scope, metadata.ExpiresAtUtc, payload.LeaseId, device, worker.ProviderId);
            ByDevice.Add(device, new(owner, connection, grant));
            if (!ByScope.TryGetValue(metadata.Scope, out var devices)) ByScope.Add(metadata.Scope, devices = []);
            devices.Add(device);
            if (metadata.ExpiresAtUtc < _nextExpiry) _nextExpiry = metadata.ExpiresAtUtc;
        }
    }

    internal static void ForgetExpiredRegions(DateTimeOffset now)
    {
        lock (Gate)
        {
            if (now < _nextExpiry) return;
            _nextExpiry = DateTimeOffset.MaxValue;
            foreach (var grant in ByDevice.Values.Select(entry => entry.Grant).ToArray())
            {
                if (grant.ExpiresAtUtc <= now) ForgetRegion(grant.DeviceId);
                else if (grant.ExpiresAtUtc < _nextExpiry) _nextExpiry = grant.ExpiresAtUtc;
            }
        }
    }

    internal static IReadOnlyList<RegionRecipient> ReleaseRegion(string owner, Guid quote, DateTimeOffset now)
    {
        var targets = new List<RegionRecipient>();
        lock (Gate)
        {
            foreach (var phase in new[] { "inference", "forward", "backward" })
            {
                var scope = RegionSourceDigests.ScopeFor(quote, phase);
                if (!ByScope.TryGetValue(scope, out var devices)) continue;
                foreach (var device in devices.ToArray())
                {
                    var recipient = ByDevice[device];
                    if (recipient.Owner != owner) continue;
                    ForgetRegion(device);
                    if (recipient.Grant.ExpiresAtUtc > now && Connections.TryGetValue(device, out var worker) &&
                        worker.ConnectionId == recipient.Connection && worker.ProviderId == recipient.Grant.ProviderUserId)
                        targets.Add(recipient);
                }
            }
        }
        return targets;
    }
}
