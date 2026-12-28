using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Backend.Features.Language.Domain;

internal sealed record WorkerProfile(Guid Id, long Ram, long Disk, long MemoryLimit, long CacheLimit,
    double? MemoryBandwidth, double? Link, double? Latency, string? Cached, bool SupportsTensorSlices = false,
    bool? DirectLanguage = null)
{
    internal decimal MinimumHourly { get; init; }
    internal bool Owned { get; init; }
    internal bool SupportsTensorTraining { get; init; }
    internal ProjectionTimingsDto? ProjectionTimings { get; init; }
    internal long ProjectionStageLimit { get; init; }
    internal const decimal SafetyFactor = .8m;
    internal static long Usable(long free) => free > 0 ? (long)decimal.Floor(free * SafetyFactor) : 0;

    // Reserve a bounded window per capability. During an upgrade a large older
    // fleet must not hide a complete tensor inference or training cohort.
    internal static WorkerProfile[] Window(IEnumerable<WorkerProfile> ordered, int limit)
    {
        var result = new List<WorkerProfile>();
        int modern = 0, training = 0;
        foreach (var profile in ordered)
        {
            if (result.Count >= limit)
            {
                if (training >= limit) break;
                if (!profile.SupportsTensorSlices || modern >= limit && !profile.SupportsTensorTraining) continue;
            }
            if (profile.SupportsTensorSlices) modern++;
            if (profile.SupportsTensorTraining) training++;
            result.Add(profile);
        }
        return result.ToArray();
    }

    // The solver keeps the first feasible plan at exactly equal cost. Preserve
    // measured ordering for the bounded search window before applying this tie-break.
    internal static WorkerOffer[] ForPlacement(IEnumerable<WorkerProfile> eligible, string prefix, int layers) =>
        eligible.OrderByDescending(p => p.Owned).Select(p => p.ToOffer(prefix, layers))
            .Where(o => o.MemoryBytes > 0 && o.CacheLimitBytes > 0).ToArray();

    internal static Guid?[] Preferred(IReadOnlyList<StagePlacement> parts) =>
        parts.Select(p => Guid.TryParse(p.Worker, out var guid) ? guid : (Guid?)null).ToArray();

    internal static long[]? StorageReservations(TransformerShape model, Workload job,
        IReadOnlyList<StagePlacement> stages, IReadOnlyList<WorkerOffer> offers)
    {
        if (!job.PhaseWeights) return null;
        var available = offers.ToDictionary(o => o.Id, o => o.CacheLimitBytes, StringComparer.Ordinal);
        return stages.Select(s => PipelinePlanner.ReserveDisk(model, job, s.Layers, available[s.Worker])).ToArray();
    }

    internal WorkerOffer ToOffer(string prefix, int layers)
    {
        LayerRange? cached = null;
        CachedTensor? tensor = null;
        if (Cached is { } key && prefix.Length > 0 && key.StartsWith(prefix, StringComparison.Ordinal))
        {
            var fields = key[prefix.Length..].Split('-');
            if (fields is ["layers" or "tensor", var first, var size] && (fields[0] == "layers" || SupportsTensorSlices) &&
                int.TryParse(first, out var start) &&
                int.TryParse(size, out var count) && start >= 0 && count > 0 && start <= layers - count)
                cached = new LayerRange(start, count);
            else if (SupportsTensorSlices && fields.Length is 6 or 8 &&
                fields is ["tensor", "0" or "1", var q, var h, var f, var n, ..] &&
                int.TryParse(q, out int head) && head >= 0 && int.TryParse(h, out int heads) && heads >= 0 &&
                int.TryParse(f, out int neuron) && neuron >= 0 && int.TryParse(n, out int neurons) && neurons > 0)
            {
                if (fields.Length == 6) tensor = new(fields[1] == "1", head, heads, neuron, neurons);
                else if (int.TryParse(fields[6], out int token) && token >= 0 &&
                    int.TryParse(fields[7], out int countTokens) && countTokens > 0)
                    tensor = new(fields[1] == "1", head, heads, neuron, neurons, token, countTokens);
            }
        }
        return new WorkerOffer(Id.ToString("N"), Math.Min(MemoryLimit, Usable(Ram)),
            Math.Clamp(MemoryBandwidth ?? 8, 0.1, 10000) * 1e9,
            Math.Clamp(Link ?? 20, 0.01, 100000) * 125000,
            Math.Clamp(Latency ?? 50, 0, 10000) / 1000, false, cached,
            Math.Min(CacheLimit, Usable(Disk)))
            {
                SupportsTensorSlices = SupportsTensorSlices, SupportsTensorTraining = SupportsTensorTraining,
                CachedTensor = tensor, DirectLanguage = DirectLanguage, ProjectionTimings = ProjectionTimings,
                ProjectionStageLimit = ProjectionStageLimit
            };
    }
}
