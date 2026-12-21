using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Transport;

namespace InfiniteGPU.Compute.Planning;

public sealed record WorkerOffer(string Id, long MemoryBytes, double ComputeBytesPerSecond,
    double LinkBytesPerSecond, double RoundTripSeconds, bool Cached = true,
    LayerRange? CachedRange = null, long CacheLimitBytes = long.MaxValue);

public sealed record Workload(int ContextTokens, int ChunkTokens, int ConcurrentSequences = 1,
    int AdapterRank = 0, int WeightBytes = sizeof(float), int Frames = 1, bool ReturnToEmbedding = false,
    int? SourceWeightBytes = null, bool InferenceOnly = false, long LeaderScratchBytes = 0)
{
    public bool Training => AdapterRank > 0 && !InferenceOnly;
    public void Validate(TransformerShape model)
    {
        if (ContextTokens < 1 || ContextTokens > model.Context || ChunkTokens < 1 || ChunkTokens > ContextTokens ||
            ConcurrentSequences is < 1 or > 256 || AdapterRank is < 0 or > 512 || WeightBytes is not (2 or 4) ||
            Frames is < 1 or > 1_000_000 || (ReturnToEmbedding && !model.Tied) || SourceWeightBytes is not (null or 2 or 4) ||
            LeaderScratchBytes < 0 || !Training && LeaderScratchBytes != 0)
            throw new ArgumentOutOfRangeException(nameof(ContextTokens), "Invalid context, chunk, precision or batch size.");
    }
}

public sealed record StagePlacement(string Worker, LayerRange Layers, long PeakBytes, double ServiceSeconds);
public sealed record PipelinePlacement(IReadOnlyList<StagePlacement> Stages, double ProjectedSeconds);

/// <summary>
/// Balances contiguous decoder blocks across heterogeneous machines. A candidate may be skipped,
/// but no machine can be reused as if it had extra memory. Budgets already include host headroom.
/// </summary>
public static partial class PipelinePlanner
{
    private const long MiB = 1L << 20;
    private const int MaxDevices = 256;
    // Managed host, libtorch, tokenizer, transport and allocator headroom. Includes the
    // cold-start peaks measured with multiple native workers, not just tensor storage.
    private const long RuntimeBytes = 192 * MiB;
    public const int ConversionBufferBytes = 4 << 20;

    public static long EstimateBytes(TransformerShape m, Workload job, LayerRange range)
    {
        m.Validate();
        job.Validate(m);
        range.Validate(m.Layers);
        return Footprint(m, job, range);
    }

    private static long Footprint(TransformerShape m, Workload job, LayerRange range)
    {
        checked
        {
            var first = range.Start == 0;
            var last = range.End == m.Layers;
            var projection = job.ReturnToEmbedding ? first : last;
            // Input-only embeddings are read by row. Full residency is required for a vocabulary projection.
            int embeddings = projection ? 1 : 0;
            long weights = (m.BlockElements * range.Count + embeddings * m.EmbeddingElements +
                (last ? m.Width : 0)) * job.WeightBytes;
            // KV is private to each stage. Training keeps the backward graph instead.
            long tokens = job.ChunkTokens;
            long kv = 2L * range.Count * job.ContextTokens * m.KeyValueWidth * job.WeightBytes *
                (job.Training ? 1 : job.ConcurrentSequences);
            long activations = tokens * (8L * m.Width + 4L * m.Expansion + 4L * m.QueryWidth) * sizeof(float);
            long scores = tokens * m.Heads * (job.Training ? tokens : job.ContextTokens) * sizeof(float);
            long head = !projection ? 0 : job.Training
                ? (3 * Math.Min(tokens * m.Vocabulary, 8L * 1024 * 1024) + tokens * m.Width) * sizeof(float)
                : m.Vocabulary * sizeof(float);
            long adapters = (2L * m.Width + m.QueryWidth + m.KeyValueWidth) *
                job.AdapterRank * range.Count * sizeof(float) * (job.Training ? 5 : 2);
            long live = job.Training
                ? ((activations + scores) * (range.Count + 1L) + 2L * tokens * m.Width * sizeof(float)) * job.ConcurrentSequences
                : activations + scores;
            // Conversion streams directly into the final representation. Equal-sized F16
            // and BF16 may still need conversion. No full-size vocabulary scratch matrix.
            long temporary = Math.Min(ConversionBufferBytes,
                Math.Max((long)m.Width * Math.Max(m.Expansion, m.QueryWidth),
                    embeddings > 0 ? m.EmbeddingElements : 0L) * (job.SourceWeightBytes ?? sizeof(float)));
            long decode = kv + activations + tokens * m.Heads * job.ContextTokens * sizeof(float) +
                (projection ? m.Vocabulary * sizeof(float) : 0L);
            // Training and evaluation share a slot. The peak is the larger of the two, never their sum.
            // A stage can be validated independently, without a peer count. Bound the leader's
            // queued prompt chunks for every possible placement of the remaining blocks.
            long overlap = first && !last ? DecoderPipeline.PrefillBufferBytes(m, job, Math.Min(m.Layers, 4)) : 0;
            return RuntimeBytes + weights + adapters + Math.Max(temporary, Math.Max(decode + overlap, live + head));
        }
    }

    /// <summary>
    /// Compare a bounded set of network, cache, compute and capacity orderings. Within each ordering
    /// find contiguous, budgeted placements by binary search. The number of candidates may exceed
    /// the allowed number of participants. A fixed cohort cap must never truncate the candidate pool.
    /// </summary>
    public static PipelinePlacement Plan(TransformerShape model, Workload job, IReadOnlyList<WorkerOffer> offers,
        int requestedStages = 0, PlacementOptions? options = null)
    {
        options ??= new();
        options.Validate();
        model.Validate();
        job.Validate(model);
        if (offers.Count is < 1 or > MaxDevices || requestedStages < 0 || requestedStages > offers.Count ||
            requestedStages > options.MaximumStages || requestedStages > model.Layers ||
            offers.DistinctBy(x => x.Id, StringComparer.Ordinal).Count() != offers.Count)
            throw new ArgumentException("Distinct workers and a feasible number of decoder stages are required.");
        foreach (var o in offers)
            if (string.IsNullOrWhiteSpace(o.Id) || o.MemoryBytes <= 0 || o.ComputeBytesPerSecond <= 0 ||
                !double.IsFinite(o.ComputeBytesPerSecond) || o.LinkBytesPerSecond <= 0 ||
                !double.IsFinite(o.LinkBytesPerSecond) || o.RoundTripSeconds < 0 || !double.IsFinite(o.RoundTripSeconds))
                throw new ArgumentException("Invalid worker metrics.");
        foreach (var o in offers) o.CachedRange?.Validate(model.Layers);

        var frames = options.Frames(job);
        var limit = Math.Min(Math.Min(offers.Count, model.Layers), options.MaximumStages);
        PipelinePlacement? best = null;
        if (requestedStages <= 1)
        {
            var whole = new LayerRange(0, model.Layers);
            long memory = Footprint(model, job, whole), disk = DiskBytes(model, job, whole);
            foreach (var item in offers)
                if (memory <= item.MemoryBytes && disk <= item.CacheLimitBytes)
                    Balance(model, job, [item], options, frames, null, ref best);
            if (limit == 1 || requestedStages == 1) return best ?? throw Insufficient();
        }

        // Every candidate layout in a single plan uses the same route observations.
        // Query each ordered pair at most once, even if an observation expires mid-search.
        if (options.ObservedLink is { } observe)
        {
            var snapshot = new Dictionary<string, Dictionary<string, LinkSample?>>(StringComparer.Ordinal);
            options = options with
            {
                ObservedLink = (first, second) =>
                {
                    if (first == second) return null;
                    if (!snapshot.TryGetValue(first, out var peers))
                        snapshot[first] = peers = new(offers.Count, StringComparer.Ordinal);
                    if (peers.TryGetValue(second, out var value)) return value;
                    return peers[second] = observe(first, second);
                }
            };
        }
        var capacities = new RoleCapacities(model, job, offers);
        var speed = offers.OrderByDescending(x => x.ComputeBytesPerSecond).ThenByDescending(x => x.LinkBytesPerSecond).ToArray();
        var capacity = offers.OrderByDescending(x => x.MemoryBytes).ThenByDescending(x => x.LinkBytesPerSecond).ToArray();
        var network = offers.OrderByDescending(x => x.LinkBytesPerSecond).ThenBy(x => x.RoundTripSeconds).ToArray();
        var latency = offers.OrderBy(x => x.RoundTripSeconds).ThenByDescending(x => x.LinkBytesPerSecond).ToArray();
        var cached = offers.OrderBy(o => o.CachedRange?.Start ?? int.MaxValue).ToArray();
        int average = Math.Max(1, model.Layers / Math.Max(1, requestedStages));
        var mixed = offers.OrderBy(o => StageTiming.For(model, job, o, average, true, false,
            options.BandwidthWeight, options.WireSeconds(o, o, model, job, false, frames))
            .Cost(0, average, 1.0 / frames)).ToArray();
        var orders = new List<WorkerOffer[]> { speed };
        foreach (var order in new[] { mixed, network, latency, capacity, cached, offers.ToArray() })
            if (!orders.Any(x => x.AsSpan().SequenceEqual(order))) orders.Add(order);
        // Previously observed good routes can join two machines far apart in a RAM-ordered list.
        if (options.ObservedLink != null && limit > 1)
        {
            foreach (var lead in cached.Take(4).Concat(mixed.Take(4)).Concat(network.Take(4)).DistinctBy(x => x.Id))
            {
                var followers = offers.Where(o => o.Id != lead.Id)
                    .OrderBy(o => options.WireSeconds(lead, o, model, job, false, frames))
                    .ThenByDescending(o => o.ComputeBytesPerSecond);
                var routes = followers.Prepend(lead).ToArray();
                if (!orders.Any(x => x.AsSpan().SequenceEqual(routes))) orders.Add(routes);
            }
        }
        var buffer = new WorkerOffer[limit];
        for (int n = requestedStages > 0 ? requestedStages : 2; n <= (requestedStages > 0 ? requestedStages : limit); n++)
        {
            var group = buffer.AsSpan(0, n);
            if (capacities.TryWarmCover(group, reverse: false)) Consider(group);
            if (capacities.TryWarmCover(group, reverse: true)) Consider(group);
            foreach (var ordering in orders)
            {
                ordering.AsSpan(0, n).CopyTo(group);
                // A prefix can be a few layers short while a lower ranked machine closes
                // the gap. Replacing just that machine retains fast links and warm weights.
                if (!Consider(group))
                {
                    if (capacities.Select(ordering, n) is not { } alternative) break;
                    Consider(alternative);
                }
                // Both the embedding and output projection need contiguous memory.
                if (group.Length > 2)
                {
                    (group[1], group[^1]) = (group[^1], group[1]);
                    Consider(group);
                }
                group.Reverse();
                Consider(group);
            }
        }
        return best ?? throw Insufficient();

        bool Consider(ReadOnlySpan<WorkerOffer> workers) =>
            Balance(model, job, workers, options, frames, capacities, ref best);

        static InvalidOperationException Insufficient() =>
            new("Insufficient memory for this model and context on the available devices.");
    }

    public static long DiskBytes(TransformerShape model, Workload job, LayerRange range) =>
        checked(StoredBytes(model, job, range) + (range.Start == 0 ? job.LeaderScratchBytes : 0));

    public static long StoredBytes(TransformerShape model, Workload job, LayerRange range)
    {
        int copies = (range.Start == 0 ? 1 : 0) +
            (range.End == model.Layers && !job.ReturnToEmbedding && !(range.Start == 0 && model.Tied) ? 1 : 0);
        return checked((model.BlockElements * range.Count + model.EmbeddingElements * copies +
            (range.End == model.Layers ? model.Width : 0)) * (job.SourceWeightBytes ?? job.WeightBytes));
    }
}
