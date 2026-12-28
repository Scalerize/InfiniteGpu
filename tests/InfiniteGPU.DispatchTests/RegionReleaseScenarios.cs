namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private static void CheckRegionReleases()
    {
        var now = DateTimeOffset.UtcNow;
        var quote = Guid.NewGuid();
        var desktop = Hardware() with
        {
            DeviceKind = ClientDeviceKind.Desktop, OperatingSystem = DeviceOperatingSystem.Windows, RegionRelease = true
        };
        var current = new WorkerConnection(Guid.NewGuid(), Provider, "first") { Capabilities = desktop };
        var other = new WorkerConnection(Guid.NewGuid(), Other, "second") { Capabilities = desktop };

        ExecutionRequestedDto Work(WorkerConnection worker, string phase = "inference") => new()
        {
            LeaseId = Guid.NewGuid(), ProviderUserId = worker.ProviderId,
            Subtask = new()
            {
                Id = Guid.NewGuid(), TaskId = Guid.NewGuid(), TaskType = TaskType.Inference,
                AssignedProviderId = worker.ProviderId, DeviceId = worker.Id,
                ExecutionSpec = new()
                {
                    RegionReuse = new(RegionSourceDigests.ScopeFor(quote, phase), now.AddMinutes(2),
                        new(new string('e', 64), []), 128, 0, Guid.NewGuid())
                }
            }
        };

        LiveWorkers.Register(current);
        LiveWorkers.Register(other);
        try
        {
            var old = Work(current);
            var latest = Work(current);
            var second = Work(other, "backward");
            LiveWorkers.TrackRegion(Requester, current.ConnectionId, old);
            LiveWorkers.TrackRegion(Requester, current.ConnectionId, latest);
            LiveWorkers.TrackRegion(Requester, other.ConnectionId, second);
            Require(LiveWorkers.ReleaseRegion(Other, quote, now).Count == 0 &&
                LiveWorkers.ReleaseRegion(Requester, Guid.NewGuid(), now).Count == 0);
            var notices = LiveWorkers.ReleaseRegion(Requester, quote, now);
            Require(notices.Count == 2 && notices.Any(n => n.Connection == current.ConnectionId &&
                    n.Grant.LeaseId == latest.LeaseId && n.Grant.ProviderUserId == Provider &&
                    n.Grant.DeviceId == current.Id && n.Grant.Scope == RegionSourceDigests.ScopeFor(quote)) &&
                notices.Any(n => n.Connection == other.ConnectionId && n.Grant.LeaseId == second.LeaseId &&
                    n.Grant.Scope == RegionSourceDigests.ScopeFor(quote, "backward")));
            Require(LiveWorkers.ReleaseRegion(Requester, quote, now).Count == 0);

            LiveWorkers.TrackRegion(Requester, current.ConnectionId, Work(current, "forward"));
            Require(LiveWorkers.Remove(current));
            LiveWorkers.Register(current);
            Require(LiveWorkers.ReleaseRegion(Requester, quote, now).Count == 0);
            LiveWorkers.TrackRegion(Requester, current.ConnectionId, latest);
            current = current with { ConnectionId = "reconnected" };
            LiveWorkers.Register(current);
            LiveWorkers.TrackRegion(Requester, "first", old);
            Require(LiveWorkers.ReleaseRegion(Requester, quote, now).Count == 0);

            LiveWorkers.TrackRegion(Requester, current.ConnectionId, Work(current));
            LiveWorkers.ForgetExpiredRegions(now.AddMinutes(3));
            Require(LiveWorkers.ReleaseRegion(Requester, quote, now).Count == 0);
            current = current with { Capabilities = desktop with { RegionRelease = false } };
            LiveWorkers.Register(current);
            LiveWorkers.TrackRegion(Requester, current.ConnectionId, Work(current));
            Require(LiveWorkers.ReleaseRegion(Requester, quote, now).Count == 0);
            Console.WriteLine("PASS region release authenticated owner, last grant, phase, disconnect, expiry and release opt-out.");
        }
        finally
        {
            LiveWorkers.Remove(current);
            LiveWorkers.Remove(other);
        }
    }
}
