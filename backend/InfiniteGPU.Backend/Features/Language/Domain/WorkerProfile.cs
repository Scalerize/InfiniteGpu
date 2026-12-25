using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Backend.Features.Language.Domain;

internal sealed record WorkerProfile(Guid Id, long Ram, long Disk, long MemoryLimit, long CacheLimit,
    double? MemoryBandwidth, double? Link, double? Latency, string? Cached)
{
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
        if (Cached is { } key && key.StartsWith(prefix, StringComparison.Ordinal) &&
            key[prefix.Length..].Split('-') is [var first, var size] && int.TryParse(first, out var start) &&
            int.TryParse(size, out var count) && start >= 0 && count > 0 && count <= layers && start <= layers - count)
            cached = new LayerRange(start, count);
        return new WorkerOffer(Id.ToString("N"), Math.Min(MemoryLimit, (long)(Ram * 0.8m)),
            Math.Clamp(MemoryBandwidth ?? 8, 0.1, 10000) * 1e9,
            Math.Clamp(Link ?? 20, 0.01, 100000) * 125000,
            Math.Clamp(Latency ?? 50, 0, 10000) / 1000, false, cached,
            Math.Min(CacheLimit, (long)(Disk * 0.8m)));
    }
}
