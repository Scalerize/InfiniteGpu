using InfiniteGPU.Compute.Transport;

namespace InfiniteGPU.Compute.Planning;

/// <summary>Cost model for the leader-to-stage RPC topology. Does not affect prices or hardware limits.</summary>
public sealed record PlacementOptions(
    int MaximumStages = 256,
    int EstimatedInputTokens = 1,
    double BandwidthWeight = 1.6,
    double LatencyWeight = 1.25,
    Func<string, string, LinkSample?>? ObservedLink = null,
    int InferenceSequences = 1)
{
    internal void Validate()
    {
        if (MaximumStages is < 1 or > 256 || EstimatedInputTokens < 1 || InferenceSequences is < 1 or > 128 ||
            !double.IsFinite(BandwidthWeight) || BandwidthWeight is < 0.1 or > 10 ||
            !double.IsFinite(LatencyWeight) || LatencyWeight is < 0.1 or > 10)
            throw new ArgumentOutOfRangeException(nameof(PlacementOptions));
    }

    internal double WireSeconds(WorkerOffer lead, WorkerOffer peer, TransformerShape shape, Workload job,
        bool last, long frames)
    {
        var path = ObservedLink?.Invoke(lead.Id, peer.Id);
        double bps = Math.Min(lead.LinkBytesPerSecond, peer.LinkBytesPerSecond);
        double rtt = lead.RoundTripSeconds + peer.RoundTripSeconds;
        if (path is { Exchanges: > 0 } observed)
        {
            if (observed.RoundTripMs is > 0 and <= 10000) rtt = observed.RoundTripMs.Value / 1000;
            if (observed.MegabitsPerSecond is > 0 and <= 100000) bps = observed.MegabitsPerSecond.Value * 125000;
        }
        // Each remote stage is called by the leader. A final untied head only returns a token during decoding.
        double positions = job.Training
            ? Math.Min(job.ChunkTokens, EstimatedInputTokens)
            : ((double)EstimatedInputTokens + job.Frames - 1) * InferenceSequences / frames;
        double requests = job.Training ? 2 : 1;
        double returned = last && !job.Training ? (job.ReturnToEmbedding ? 1 : 0) : positions;
        double bytes = (positions + returned) * shape.Width * sizeof(float) + 2 * 60;
        return requests * (LatencyWeight * rtt + BandwidthWeight * bytes / bps);
    }

    internal long Frames(Workload job) => job.Training
        ? (long)job.Frames * Math.Max(1L, (EstimatedInputTokens + (long)job.ChunkTokens - 1) / job.ChunkTokens)
        : (job.Frames + (EstimatedInputTokens - 1L) / job.ChunkTokens) * InferenceSequences;
}
