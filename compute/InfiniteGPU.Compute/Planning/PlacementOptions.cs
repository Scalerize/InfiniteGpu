using InfiniteGPU.Compute.Transport;

namespace InfiniteGPU.Compute.Planning;

/// <summary>Cost model for the leader-to-stage RPC topology. Does not affect prices or hardware limits.</summary>
public sealed record PlacementOptions(
    int MaximumStages = 256,
    int EstimatedInputTokens = 1,
    double BandwidthWeight = 1.6,
    double LatencyWeight = 1.25,
    Func<string, string, LinkSample?>? ObservedLink = null,
    int InferenceSequences = 1,
    int SearchSteps = 65536)
{
    /// <summary>Several logical stages in one process share its memory ceiling.
    /// Independent workers each have their own offer and do not need a common cap.</summary>
    public long SharedMemoryBytes { get; init; }

    /// <summary>The host can supply groups of frozen tensors while its stage is running.</summary>
    public bool AllowWeightPhases { get; init; }
    /// <summary>The source exposes native row order, including for vocabulary matrices.</summary>
    public bool AllowWeightRows { get; init; }
    /// <summary>The pinned source and the runtime can materialize partial decoder tensors.</summary>
    public bool AllowTensorSlices { get; init; }

    internal void Validate()
    {
        if (SearchSteps < 0 || SharedMemoryBytes < 0 || MaximumStages is < 1 or > 256 ||
            EstimatedInputTokens < 1 || InferenceSequences is < 1 or > 128 ||
            !double.IsFinite(BandwidthWeight) || BandwidthWeight is < 0.1 or > 10 ||
            !double.IsFinite(LatencyWeight) || LatencyWeight is < 0.1 or > 10)
            throw new ArgumentOutOfRangeException(nameof(PlacementOptions));
    }

    // Precision, prefill and concurrency trials all use the same picture of the network.
    // Avoid observing the same route again even when a proposed placement did not fit.
    internal PlacementOptions Snapshot()
    {
        if (ObservedLink is not { } observe) return this;
        var samples = new Dictionary<(string, string), LinkSample?>();
        return this with
        {
            ObservedLink = (first, second) =>
            {
                if (first == second) return null;
                if (samples.TryGetValue((first, second), out var prior)) return prior;
                return samples[(first, second)] = observe(first, second);
            }
        };
    }

    internal double WireSeconds(WorkerOffer lead, WorkerOffer peer, TransformerShape shape, Workload job,
        bool last, long frames) => WireSeconds(lead, peer, shape, job, last, frames, out _);

    private (double Bandwidth, double Latency) Link(WorkerOffer lead, WorkerOffer peer)
    {
        var path = ObservedLink?.Invoke(lead.Id, peer.Id);
        double bps = Math.Min(lead.LinkBytesPerSecond, peer.LinkBytesPerSecond);
        double rtt = lead.RoundTripSeconds + peer.RoundTripSeconds;
        if (path is { Exchanges: > 0 } observed)
        {
            if (observed.RoundTripMs is > 0 and <= 10000) rtt = observed.RoundTripMs.Value / 1000;
            if (observed.MegabitsPerSecond is > 0 and <= 100000) bps = observed.MegabitsPerSecond.Value * 125000;
        }
        return (bps, rtt);
    }

    internal double ExchangeSeconds(WorkerOffer lead, WorkerOffer peer, double calls, double bytes)
    {
        var (bps, rtt) = Link(lead, peer);
        return LatencyWeight * calls * rtt + BandwidthWeight * (bytes + 120 * calls) / bps;
    }

    internal double WireSeconds(WorkerOffer lead, WorkerOffer peer, TransformerShape shape, Workload job,
        bool last, long frames, out double lookupSeconds)
    {
        var (bps, rtt) = Link(lead, peer);
        // Each remote stage is called by the leader. A final untied head only returns a token during decoding.
        double positions = job.Training
            ? Math.Min(job.ChunkTokens, EstimatedInputTokens)
            : ((double)EstimatedInputTokens + job.Frames - 1 +
                ContextReplay.For(shape, job, EstimatedInputTokens, job.Frames).Positions) * InferenceSequences / frames;
        double requests = job.Training ? 2 : 1;
        double returned = last && !job.Training ? (job.ReturnToEmbedding ? 1 : 0) : positions;
        double bytes = (positions + returned) * shape.Width * sizeof(float) + positions * job.PositionBytes(shape) + 2 * 60;
        lookupSeconds = 0;
        if (shape.Delta?.Streams != null)
        {
            // The final mixer reduces all streams before the head. For a local loss the last
            // follower exchanges one state in each direction and receives one target per row.
            double output = !last ? positions * shape.StateWidth * sizeof(float) :
                job.Training && !job.ReturnToEmbedding ? positions * sizeof(int) / requests :
                returned * shape.Width * sizeof(float);
            bytes = positions * (shape.StateWidth * (double)sizeof(float) + job.PositionBytes(shape)) + output + 2 * 60;
            // The cut is still unknown here. Count layer addresses once, on the forward path.
            if (shape.LookupBytes != 0) lookupSeconds = BandwidthWeight * positions * sizeof(int) / bps;
        }
        double cost = requests * (LatencyWeight * rtt + BandwidthWeight * bytes / bps);
        if (shape.CrossAttention == null) return cost;
        var source = SourceTransfer.For(shape.CrossAttention, job.ChunkTokens, InferenceSequences);
        double sent = (double)source.Positions * shape.Width * job.WeightBytes + source.Calls * 2.0 * 60;
        if (last && job.ReturnToEmbedding) sent += (double)source.ExtraProjections * shape.Width * job.WeightBytes;
        return cost + (LatencyWeight * rtt * source.Calls + BandwidthWeight * sent / bps) / frames;
    }

    internal long Frames(Workload job, TransformerShape? model = null) => job.Training
        ? (long)job.Frames * Math.Max(1L, (EstimatedInputTokens + (long)job.ChunkTokens - 1) / job.ChunkTokens)
        : checked((job.Frames + (EstimatedInputTokens - 1L) / job.ChunkTokens +
            (model == null ? 0 : ContextReplay.For(model, job, EstimatedInputTokens, job.Frames).Positions / job.ChunkTokens))
            * InferenceSequences + SourceTransfer.For(model?.CrossAttention, job.ChunkTokens, InferenceSequences).ExtraCalls);
}
