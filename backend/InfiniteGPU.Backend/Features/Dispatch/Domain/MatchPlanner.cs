namespace InfiniteGPU.Backend.Features.Dispatch.Domain;

internal sealed record Candidate(
    Guid DeviceId, string ProviderId, string ConnectionId, long AvailableRam, long AvailableVideo, long AvailableDisk,
    int Active, int Slots, double Tops, double Mbps, double Latency,
    Guid Id, Guid TaskId, Guid? BatchGroupId, DateTime CreatedAt, bool Retry, int CachePreference,
    long Ram, long Video, long Disk, decimal Safety, bool Cooperative, int ShardIndex, int ShardCount,
    DateTime MeasuredAt = default, int ProtocolVersion = HardwareCapabilitiesDto.ProfileProtocol,
    bool UnifiedMemory = false, double RequiredMbps = 0, double RequiredTops = 0,
    bool AutomaticOnnx = false, bool NeedsRegionElection = false, bool HasGraphWork = false, bool MixedOwner = false,
    string? Primary = null, double UsedTops = 0, string? RequiredChip = null)
{
    // A processor required solely to meet this lease's minimum is not a request flag.
    // Charge its driver separately, exactly like the SQL usage aggregate.
    internal string? PinnedChip { get; init; }
    internal decimal HostReservation => decimal.Ceiling(Ram / Safety) +
        (PinnedChip != null ? decimal.Ceiling(OnnxMemory.AcceleratorOverhead / Safety) : 0) +
        (UnifiedMemory ? decimal.Ceiling(Video / Safety) : 0);

    // Same tie-break as RegionPlacement. When there is no useful measurement
    // or two devices cost the same time, prefer the owner's unbilled capacity.
    internal double GraphRate { get; init; }
    internal (double Rate, bool Free) GraphRank => (GraphRate, HasGraphWork && MixedOwner);
}

/// <summary>One row per eligible device and job. Never materializes model data or tensor payloads.</summary>
internal static class MatchPlanner
{
    public static List<Candidate> Select(IReadOnlyCollection<Candidate> pairs, int budget, int freeSessions = int.MaxValue)
    {
        if (pairs.Count == 0 || budget < 1) return [];
        var candidates = pairs.Where(p => !p.NeedsRegionElection)
            .GroupBy(p => (p.Cooperative, Id: p.Cooperative ? p.TaskId : p.Id))
            .OrderByDescending(group => group.First().Retry)
            .ThenBy(group => group.First().CreatedAt)
            .ThenBy(group => group.Count())
            .ThenBy(group => group.Key.Id);

        var reservations = new Dictionary<Guid, Reservation>();
        var decisions = new List<Candidate>(budget);
        foreach (var task in candidates)
        {
            if (task.Key.Cooperative)
            {
                if (freeSessions <= 0) continue;
                var group = MatchGroup(task, reservations, budget - decisions.Count);
                if (group.Count == 0) continue;
                freeSessions--;
                foreach (var choice in group)
                {
                    decisions.Add(choice);
                    reservations[choice.DeviceId].Reserve(choice);
                }
            }
            else
            {
                Candidate? selected = null;
                Reservation? slot = null;
                foreach (var pair in task)
                {
                    var current = Slot(reservations, pair.DeviceId);
                    if (!current.Fits(pair)) continue;
                    if (selected is not null && Rank(pair, current).CompareTo(Rank(selected, slot!)) <= 0) continue;
                    selected = pair;
                    slot = current;
                }

                if (selected is null) continue;
                decisions.Add(selected);
                slot!.Reserve(selected);
            }
            if (decisions.Count >= budget) break;
        }
        return decisions;
    }

    private static Reservation Slot(Dictionary<Guid, Reservation> reservations, Guid deviceId)
    {
        if (!reservations.TryGetValue(deviceId, out var slot)) reservations[deviceId] = slot = new Reservation();
        return slot;
    }

    private static IReadOnlyCollection<Candidate> MatchGroup(IEnumerable<Candidate> group,
        Dictionary<Guid, Reservation> reservations, int remaining)
    {
        var size = group.First().ShardCount;
        if (size < 1 || size > remaining) return [];
        var stages = new Dictionary<int, Candidate[]>(size);
        foreach (var stage in group.GroupBy(c => c.Id))
        {
            var head = stage.First();
            if (head.BatchGroupId != head.TaskId || head.ShardCount != size || head.ShardIndex < 0 ||
                head.ShardIndex >= size || stages.ContainsKey(head.ShardIndex)) return [];

            var available = stage.Where(p => Slot(reservations, p.DeviceId).Fits(p))
                .OrderByDescending(p => Rank(p, reservations[p.DeviceId])).ToArray();
            if (available.Length == 0) return [];
            stages.Add(head.ShardIndex, available);
        }
        if (stages.Count != size) return [];

        // An oversized first choice can block the only viable placement for another stage.
        // Augmenting paths find a complete bipartite matching or leave the whole cohort untouched.
        var matches = new Dictionary<Guid, Candidate>(size);
        var visited = new HashSet<Guid>();
        foreach (var stage in stages.OrderBy(p => p.Value.Length).ThenBy(p => p.Key))
        {
            visited.Clear();
            if (!Augment(stage.Key)) return [];
        }
        return matches.Values;

        bool Augment(int index)
        {
            // Take a free candidate first when moving the incumbent would lose a stronger
            // placement (e.g. breaking a measured link or evicting an already cached stage).
            var available = stages[index].FirstOrDefault(p =>
                !visited.Contains(p.DeviceId) && !matches.ContainsKey(p.DeviceId));
            if (available is not null)
            {
                var preferred = stages[index][0];
                if (preferred.DeviceId == available.DeviceId || preferred.CachePreference == available.CachePreference ||
                    matches.TryGetValue(preferred.DeviceId, out var incumbent) &&
                    incumbent.CachePreference >= preferred.CachePreference)
                {
                    matches.Add(available.DeviceId, available);
                    return true;
                }
            }
            foreach (var pair in stages[index])
            {
                if (!visited.Add(pair.DeviceId)) continue;
                if (matches.TryGetValue(pair.DeviceId, out var previous) && !Augment(previous.ShardIndex)) continue;
                matches[pair.DeviceId] = pair;
                return true;
            }
            return false;
        }
    }

    // Parallel windows should keep spreading after every PC has one. A one-stage pipeline
    // has no execution plan, so its independent rows use the task itself as the batch.
    private static (int, (double, bool), int, int, double, double, double, long, Guid) Rank(Candidate pair, Reservation reserved)
        => (-reserved.Load(pair), pair.GraphRank,
            pair.CachePreference, -(pair.Active + reserved.Count), SpeedScore(pair), pair.Mbps,
            -pair.Latency, pair.AvailableRam - reserved.Ram, pair.DeviceId);

    // Eligibility, warm placements and queue fairness are hard priorities. Within a tier, use
    // diminishing returns so that theoretical TOPS alone cannot outrank a usable network path.
    private static double SpeedScore(Candidate pair)
    {
        double mbps = Math.Clamp(pair.Mbps, 0, 100000);
        double latency = pair.Latency == double.MaxValue ? 100 : Math.Clamp(pair.Latency, 0, 10000);
        double compute = Math.Clamp(pair.Tops, 0, 10000);
        return (pair.Cooperative ? 1.6 : 1.1) * Math.Log2(1 + mbps / 10) +
            Math.Log2(1 + compute) - (pair.Cooperative ? 1.25 : 0.6) * Math.Log2(1 + latency / 20);
    }

    private sealed class Reservation
    {
        public int Count { get; private set; }
        private bool _languageBusy;
        public long Ram { get; private set; }
        private long Video { get; set; }
        private long Disk { get; set; }
        private double Network { get; set; }
        private double Compute { get; set; }
        private readonly Dictionary<Guid, int> _batches = [];

        private static Guid? Batch(Candidate job) => job.BatchGroupId ?? (job.ShardCount > 1 ? job.TaskId : null);

        public int Load(Candidate job) => Batch(job) is { } batch ? _batches.GetValueOrDefault(batch) : 0;

        public bool Fits(Candidate job) =>
            Count < job.Slots && !(job.Cooperative && _languageBusy) && job.Safety > 0 &&
            // SQL charges each allocation separately. Rounding a combined amount can admit one
            // byte more than the remaining unified pool when both reservations are fractional.
            job.HostReservation <= job.AvailableRam - Ram &&
            job.Video <= (job.AvailableVideo - Video) * job.Safety &&
            (job.RequiredMbps <= 0 || job.RequiredMbps <= job.Mbps - Network) &&
            (job.RequiredTops <= 0 || job.RequiredTops <= job.Tops - Compute) &&
            job.Disk <= (job.AvailableDisk - Disk) * job.Safety;

        public void Reserve(Candidate job)
        {
            Count++;
            _languageBusy |= job.Cooperative;
            Ram += (long)job.HostReservation;
            long video = (long)decimal.Ceiling(job.Video / job.Safety);
            Video += video;
            Network += job.RequiredMbps;
            Compute += job.RequiredTops;
            Disk += (long)decimal.Ceiling(job.Disk / job.Safety);
            if (Batch(job) is { } batch) _batches[batch] = _batches.GetValueOrDefault(batch) + 1;
        }
    }
}
