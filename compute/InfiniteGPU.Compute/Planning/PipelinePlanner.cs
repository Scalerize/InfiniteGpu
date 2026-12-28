using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Transport;

namespace InfiniteGPU.Compute.Planning;

public sealed record WorkerOffer(string Id, long MemoryBytes, double ComputeBytesPerSecond,
    double LinkBytesPerSecond, double RoundTripSeconds, bool Cached = true,
    LayerRange? CachedRange = null, long CacheLimitBytes = long.MaxValue)
{
    public bool SupportsTensorSlices { get; init; }
    public bool SupportsTensorTraining { get; init; }
    public bool SupportsTensorWork(Workload job) =>
        SupportsTensorSlices && (!job.Training || SupportsTensorTraining);
    public bool? DirectLanguage { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public InfiniteGPU.Contracts.Models.ProjectionTimingsDto? ProjectionTimings { get; init; }
    // A planning hint derived from server capacity. Never accept a limit from a serialized offer.
    [System.Text.Json.Serialization.JsonIgnore]
    public long ProjectionStageLimit { get; init; }
    public bool CanProject(long peakBytes) => peakBytes > 0 &&
        peakBytes <= ProjectionStageLimit && ProjectionStageLimit <= MemoryBytes;
    public CachedTensor? CachedTensor { get; init; }
}

public readonly record struct CachedTensor(bool Leader, int FirstHead, int Heads, int FirstNeuron, int Neurons,
    int FirstToken = 0, int TokenCount = 0)
{
    internal bool Matches(TensorSlice slice) => Leader == (slice.Index == 0) && FirstHead == slice.FirstHead &&
        Heads == slice.Heads && FirstNeuron == slice.FirstNeuron && Neurons == slice.Neurons &&
        FirstToken == slice.FirstToken && TokenCount == slice.TokenCount;
}

public sealed partial record Workload(int ContextTokens, int ChunkTokens, int ConcurrentSequences = 1,
    int AdapterRank = 0, int WeightBytes = sizeof(float), int Frames = 1, bool ReturnToEmbedding = false,
    int? SourceWeightBytes = null, bool InferenceOnly = false, long LeaderScratchBytes = 0,
    long MatrixWorkspaceBytes = 0, double MatrixRelativeTolerance = 1e-5, long RuntimeBytes = 192L << 20)
{
    /// <summary>Memory fallback. Read frozen projections in bounded tiles from the local cache.</summary>
    public bool StreamWeights { get; init; }
    // Older training archives authenticate a whole file. Their selected factors
    // must be verified in a temporary local file before feeding the native process.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool SpoolAdapter { get; init; }
    /// <summary>Keep fixed parameters and one complete group of streamed projections in the private directory.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool PhaseWeights { get; init; }
    /// <summary>A group may consist of a contiguous row interval of a projection.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool SliceWeightRows { get; init; }
    /// <summary>Retain layer group boundaries for training and recompute each preceding group during backward.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool CheckpointActivations { get; init; }
    /// <summary>Optional schedule for a fitted assignment. Replay the prefix marked r
    /// in each stage and retain its final group marked k. Omitted for minimum memory.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public string? CheckpointPattern { get; init; }
    internal bool AdaptCheckpointGroups { get; init; }
    /// <summary>Zero keeps the attention history in RAM. Otherwise read this many keys and values
    /// at a time from the isolated worker's scratch directory. A training job uses this
    /// history only while evaluating the adapter, never for a gradient pass.</summary>
    public int AttentionPageTokens { get; init; }
    public long LeaderTokenizerBytes { get; init; }
    public long LeaderTokenizerFileBytes { get; init; }
    /// <summary>Incoming encoder activations, transferred once to the decoder leader.</summary>
    public long LeaderMediaFileBytes { get; init; }

    public int PositionBytes(TransformerShape model) =>
        LeaderMediaFileBytes > 0 && model.Axes != null ? 3 * sizeof(int) : 0;

    public long LeaderCodeFileBytes(TransformerShape model) => model.Hybrid?.Feedback is { } output
        ? CodebookReceipt.Size(Frames, output.Codes.Codebooks) : 0;

    internal long MediaWorkspace(TransformerShape model) => LeaderMediaFileBytes == 0 ? 0 :
        checked(8L * ChunkTokens * model.Width + 64L * ContextTokens + (128L << 10));

    public Workload WithTokenizer(long fileBytes, int expansion)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(fileBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(expansion);
        return this with { LeaderTokenizerFileBytes = fileBytes, LeaderTokenizerBytes = checked(fileBytes * expansion) };
    }

    public bool Training => AdapterRank > 0 && !InferenceOnly;

    // Keep the projection cost model identical across layer and tensor plans.
    internal double ProjectionBytes => WeightBytes * (Training ? 3d : 1);

    /// <summary>Set only by producers that disallow generation for the entire lease.
    /// Older assignments and interactive training retain their evaluation budget.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool TrainingOnly { get; init; }

    /// <summary>Evaluation on a trainable stage is exclusive. ConcurrentSequences still sets its microbatch window.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int EvaluationSlots => TrainingOnly ? 0 : Training ? 1 : ConcurrentSequences;

    public void RequireEvaluation()
    {
        if (TrainingOnly) throw new InvalidOperationException("This lease only permits training.");
    }

    internal void ValidateMode()
    {
        if (SpoolAdapter && AdapterRank <= 0)
            throw new InvalidDataException("A restore buffer requires an adapter.");
        if (SliceWeightRows && !PhaseWeights)
            throw new InvalidDataException("A row interval requires replaceable weights.");
        if (PhaseWeights && (!StreamWeights || ResidentProjections != null))
            throw new InvalidDataException("Weight phases require streamed projections without resident copies.");
        if (TrainingOnly && (!Training || AttentionPageTokens != 0))
            throw new InvalidDataException("A training-only assignment cannot reserve an evaluation cache.");
    }

    public void Validate(TransformerShape model)
    {
        ValidateMode();
        ResidentProjections?.Validate(model, StreamWeights);
        if (CheckpointActivations && !Training)
            throw new InvalidDataException("Activation checkpoints require an active training objective.");
        if (CheckpointPattern is { } pattern && (!CheckpointActivations || pattern.Length != model.Layers ||
            pattern.Length == 0 || pattern[^1] != 'k' || pattern.AsSpan().ContainsAnyExcept('r', 'k')))
            throw new InvalidDataException("Invalid layer replay schedule.");
        if (AttentionPageTokens < 0 || AttentionPageTokens > ContextTokens ||
            (long)AttentionPageTokens * model.KeyValueWidth > Array.MaxLength / (2 * sizeof(float)))
            throw new InvalidDataException("Invalid decoder attention page size.");
        if (StreamWeights && MatrixWorkspaceBytes != 0)
            throw new InvalidDataException("Streamed projections do not use a matrix workspace.");
        if (AdapterRank != 0 && model.Hybrid?.Feedback != null)
            throw new NotSupportedException("This output requires a different training objective.");
        if (AdapterRank != 0 && model.Latent != null)
            throw new NotSupportedException("Latent attention requires an inference lease without query/value adapters.");
        if (model.CrossAttention is { } source && (AdapterRank != 0 || ContextTokens < source.PrefixTokens))
            throw new InvalidDataException("A conditional decoder requires its complete prefix and an inference lease.");
        if (ContextTokens < 1 || ContextTokens > model.Context || ChunkTokens < 1 || ChunkTokens > ContextTokens ||
            ConcurrentSequences is < 1 or > 256 || AdapterRank is < 0 or > 512 || WeightBytes is not (2 or 4) ||
            Frames is < 1 or > 1_000_000 || (ReturnToEmbedding && !model.Tied) || SourceWeightBytes is not (null or 2 or 4) ||
            LeaderScratchBytes < 0 || !Training && LeaderScratchBytes != 0 || LeaderTokenizerBytes < 0 ||
            LeaderTokenizerFileBytes < 0 || LeaderMediaFileBytes < 0 || LeaderMediaFileBytes > 0 &&
                (Training || ConcurrentSequences != 1 || model.Gated == null && model.Hybrid == null &&
                    model.Tower == null && model.Axes == null && model.CrossAttention == null) ||
            model.Hybrid?.Feedback is { } feedback && (ConcurrentSequences != 1 ||
                LeaderMediaFileBytes != 0 || Frames > feedback.MaxFrames) ||
            MatrixWorkspaceBytes < 0 || RuntimeBytes <= 0 ||
            !double.IsFinite(MatrixRelativeTolerance) || MatrixRelativeTolerance < 0)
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
    private const int MaxDevices = 256;
    public const int ConversionBufferBytes = 4 << 20;
    public const int MaximumPrefixMaskBytes = 8 << 20;

    public static long EstimateBytes(TransformerShape m, Workload job, LayerRange range)
    {
        m.Validate();
        job.Validate(m);
        range.Validate(m.Layers);
        return Footprint(m, job, range);
    }

    private static long Footprint(TransformerShape m, Workload job, LayerRange range) =>
        Footprint(m, job, range, 0, out _);

    private static long Footprint(TransformerShape m, Workload job, LayerRange range, long capacity, out int group) =>
        Footprint(m, job, range, capacity, out group, out _);

    private static long Footprint(TransformerShape m, Workload job, LayerRange range, long capacity, out int group,
        out long running)
    {
        checked
        {
            long collective = 0, conversion = 0;
            var adapterShape = m;
            long? hybridWeights = null;
            if (range.Slice is { } slice)
            {
                slice.ValidateAssignment(m, job, range);
                if (slice.Index == 0) collective = DecoderPipeline.TensorBufferBytes(m, job, slice.Count);
                if (job.Training)
                {
                    // Private differentiable part inputs, outputs, and one residual derivative.
                    collective += (long)job.ChunkTokens * m.Width * sizeof(float) *
                        (4L * TensorTraining.Passes(m, slice) + 2);
                    // Private gate and convolved features accompany the reduced state
                    // parameters through two local graphs, including their derivatives.
                    if (m.StateSpace is { } mixer)
                        collective += (long)job.ChunkTokens * m.Layers * sizeof(float) *
                            (4L * mixer.Projected + 8L * slice.Neurons);
                    if (slice.Index > 0 && TensorTraining.Synchronizes(m, slice))
                        collective += 4 * TensorTraining.TileBytes(m, job.AdapterRank);
                }
                if (slice.Index == 0 && m.Delta?.Streams is { } streams) collective += streams.TensorBytes(m, job);
                // Accumulate the output projection in FP32 before a sparse router.
                // This tile is needed during inference, not just weight loading.
                if (slice.Heads > 0 && TensorCalls.AttentionExtraBytes(m, job) != 0)
                    collective += ConversionBufferBytes;
                hybridWeights = m.Hybrid?.SliceBytes(m, job, slice);
                if (m.Storage != null)
                {
                    collective += m.Storage.SliceWorkspace(m, job.StreamWeights, job.ChunkTokens);
                    if (!job.StreamWeights) conversion = 2L * ConversionBufferBytes;
                }
                m = slice.Local(m);
                if (m.StateSpace is { } state)
                {
                    // A_log is always FP32, even with BF16 projections.
                    collective += (long)m.Layers * m.Expansion * state.States * (sizeof(float) - job.WeightBytes);
                    // The gate and the convolved features survive the first reduction. A native
                    // BF16 residual can also span both calls on the input provider.
                    long saved = 2L * m.Expansion;
                    if (slice.Index == 0 && job.WeightBytes == 2 && !state.FloatResidual) saved += m.Width;
                    collective += saved * job.ChunkTokens * job.WeightBytes * job.EvaluationSlots;
                }
            }
            var first = range.Start == 0 && range.Slice is not { Index: > 0 };
            var last = range.End == m.Layers && range.Slice is not { Index: > 0 };
            var feedback = m.Hybrid?.Feedback;
            int vocabulary = range.Slice is { TokenCount: > 0 } partial ? partial.TokenCount : m.Vocabulary;
            var projection = feedback == null &&
                (range.Slice is { TokenCount: > 0 } || (job.ReturnToEmbedding ? first : last));
            // Input-only embeddings are read by row. Full residency is required for a vocabulary projection.
            long embeddings = projection ? (long)vocabulary * m.Width : 0;
            long weights = hybridWeights ?? m.Hybrid?.Bytes(m, range, job.ReturnToEmbedding, job.WeightBytes, job.StreamWeights) ??
                m.Storage?.ResidentBytes(m, range, projection, job.WeightBytes, job.StreamWeights) ??
                (m.Gated != null && range.Slice is { } gated ? m.Gated.SliceBytes(m, job, gated) :
                job.StreamWeights ? StreamedBytes(m, range, job.WeightBytes) :
                m.Gated?.Bytes(m, range, job.WeightBytes) ??
                ((range.Slice?.LayerElements(m, false) ?? m.BlockElements * range.Count) + embeddings +
                (last ? m.FinalElements : 0) + (first ? m.PositionElements : 0)) * job.WeightBytes);
            if ((range.SliceRetention ?? job.ResidentProjections) is { } retained)
                weights += retained.Bytes(m, range, projection, job.WeightBytes);
            if (job.PhaseWeights) weights += WeightPhasePlan.Measure(m, job, range).Metadata;
            if (m.Storage?.Packing?.Profiles != null)
                weights += m.Storage.ActivationBytes(m, range, projection, job.ChunkTokens);
            // Each interval lookup sorts one ordinal per row. Position lookups build
            // their own index list and reuse the token lookup's sort buffer budget.
            if (job.SliceWeightRows && first)
                weights += (sizeof(long) + (m.LearnedPositions ? sizeof(int) : 0L)) * job.ChunkTokens;
            // KV is private to each stage. Training keeps the backward graph instead.
            long tokens = job.ChunkTokens;
            var layout = AttentionLayout.For(m, range);
            long head = !projection ? 0 : job.Training
                ? VocabularyTiles.TrainingBytes(m, job)
                : (long)vocabulary * sizeof(float);
            long adapters = AdapterLayout.Elements(first && job.Training ? adapterShape : m, range, job.AdapterRank)
                * sizeof(float) * (job.Training ? 5 : 2);
            long leader = first ? job.LeaderTokenizerBytes + job.MediaWorkspace(m) + (feedback?.Workspace(job.Frames) ?? 0L) : 0;
            if (m.Scaling is { Adaptive: true } scale)
            {
                weights += (long)m.RotaryChannels * (sizeof(double) + sizeof(float));
                if (first && !job.TrainingOnly && scale.OriginalContext < job.ContextTokens)
                    leader += (scale.OriginalContext + 1L) * sizeof(int) * job.EvaluationSlots;
            }
            // The first worker prepares the lookup addresses for the whole prompt.
            // Other workers see only the rows for their own layers.
            long addresses = range.Slice != null ? 0 : first || m.Latent != null ? m.LookupBytes :
                (long)DecoderPayload.AddressesPerRow(m.Delta?.Streams?.Lexical, range) * sizeof(int);
            long shared = job.RuntimeBytes + weights + adapters + job.MatrixWorkspaceBytes + leader + collective +
                4L * tokens * (job.PositionBytes(m) + addresses);
            if (m.Latent != null && range.Slice is not { Heads: 0 }) shared += m.Latent.Workspace(m, job, range);
            if (projection && m.CrossAttention is { HistoryTokens: > 0 } filter)
                shared += (long)Math.Min(filter.HistoryTokens, job.ContextTokens) * sizeof(long) * job.EvaluationSlots;
            long frame = capacity <= shared + head ? 0 : Math.Max(0,
                (capacity - shared - head) / job.ConcurrentSequences - 2L * tokens * m.StateWidth * sizeof(float));
            var activations = ActivationMemory.For(m, job, range, layout.Count, frame);
            group = activations.GroupSize;
            long inferenceScores = job.TrainingOnly ? 0 : layout.Scores(m, job);
            long live = job.Training
                ? (activations.Retained + activations.Workspace + activations.Scores +
                    2L * tokens * m.StateWidth * sizeof(float)) * job.ConcurrentSequences
                : activations.Workspace + inferenceScores;
            // Conversion streams directly into the final representation. Equal-sized F16
            // and BF16 may still need conversion. No full-size vocabulary scratch matrix.
            long temporary = Math.Min(ConversionBufferBytes,
                Math.Max((long)m.Width * Math.Max(m.Expansion, m.QueryWidth), embeddings) *
                    (job.SourceWeightBytes ?? sizeof(float)));
            if (first && m.Tied && range.Slice is { TokenCount: > 0 } && !job.StreamWeights)
                conversion = Math.Max(conversion, 2L * ConversionBufferBytes);
            temporary = Math.Max(temporary, conversion);
            running = shared + live + head;
            if (job.TrainingOnly) return Math.Max(shared + temporary, running);
            long decode = layout.StateBytes(m, job) + (m.Delta?.AuxiliaryStateBytes(m, job, range) ?? 0L) +
                activations.Workspace + inferenceScores +
                (projection ? (long)vocabulary * sizeof(float) : 0L);
            // Training and evaluation share a slot. The peak is the larger of the two, never their sum.
            // A stage can be validated independently, without a peer count. Bound the leader's
            // queued prompt chunks for every possible placement of the remaining blocks.
            long overlap = first && !last ? DecoderPipeline.PrefillBufferBytes(m, job,
                Math.Min(m.Layers, m.CrossAttention == null ? 4 : 5)) : 0;
            running = Math.Max(shared + decode + overlap, running);
            return Math.Max(shared + temporary, running);
        }
    }

    /// <summary>
    /// Jointly select the workers and layer boundaries under the deployment's search budget.
    /// A large fleet uses capacity, link, cache and compute proposals. The number of candidates may exceed
    /// the allowed number of participants. A fixed cohort cap must never truncate the candidate pool.
    /// </summary>
    public static PipelinePlacement Plan(TransformerShape model, Workload job, IReadOnlyList<WorkerOffer> offers,
        int requestedStages = 0, PlacementOptions? options = null)
    {
        var routing = (options ?? new PlacementOptions()).Snapshot();
        var regular = FindPlan(model, job, offers, requestedStages, routing);
        if (regular != null) return regular;
        // Unlike Fit, Plan promises to keep the workload unchanged.
        if (routing.AllowTensorSlices && requestedStages != 1 && job is
            { PhaseWeights: false, MatrixWorkspaceBytes: 0, ResidentProjections: null } &&
            TensorTraining.Supports(model, job) &&
            TensorSlice.Supports(model) && FitTensors(model, job, offers, requestedStages, routing, false,
                default, exact: true) is { Placement: { } parallel })
            return parallel;
        throw new InvalidOperationException("Insufficient memory for this model and context on the available devices.");
    }

    private static PipelinePlacement? FindPlan(TransformerShape model, Workload job, IReadOnlyList<WorkerOffer> offers,
        int requestedStages, PlacementOptions options, CancellationToken ct = default)
    {
        options.Validate();
        model.Validate();
        job.Validate(model);
        if (offers.Count is < 1 or > MaxDevices || requestedStages < 0 || requestedStages > offers.Count ||
            requestedStages > options.MaximumStages || requestedStages > model.Layers && !options.AllowTensorSlices ||
            offers.DistinctBy(x => x.Id, StringComparer.Ordinal).Count() != offers.Count)
            throw new ArgumentException("Distinct workers and a feasible number of decoder stages are required.");
        foreach (var o in offers)
            if (string.IsNullOrWhiteSpace(o.Id) || o.MemoryBytes <= 0 || o.ComputeBytesPerSecond <= 0 ||
                !double.IsFinite(o.ComputeBytesPerSecond) || o.LinkBytesPerSecond <= 0 ||
                !double.IsFinite(o.LinkBytesPerSecond) || o.RoundTripSeconds < 0 || !double.IsFinite(o.RoundTripSeconds))
                throw new ArgumentException("Invalid worker metrics.");
        foreach (var o in offers) o.CachedRange?.Validate(model.Layers);
        if (requestedStages > model.Layers) return null;

        // A complete set of read-only weights is a lower bound for all ordinary
        // layouts, irrespective of placement, precision or duplicated endpoint data.
        if (!job.PhaseWeights && !CanStoreOneCopy(model, job, offers)) return null;
        offers = ProjectionRates(model, job, options, offers) ?? offers;
        var frames = options.Frames(job, model);
        var limit = Math.Min(Math.Min(offers.Count, model.Layers), options.MaximumStages);
        PipelinePlacement? best = null;
        if (requestedStages <= 1)
        {
            var whole = new LayerRange(0, model.Layers);
            long memory = Footprint(model, job, whole), disk = DiskBytes(model, job, whole);
            foreach (var item in offers)
                if (memory <= item.MemoryBytes && disk <= item.CacheLimitBytes)
                    Balance(model, job, [item], options, frames, null, ref best);
            if (limit == 1 || requestedStages == 1) return best;
        }

        var capacities = new RoleCapacities(model, job, offers);
        int minimum = capacities.MinimumStages();
        if (minimum > (requestedStages == 0 ? limit : requestedStages)) return best;
        var exact = new PlacementSearch(model, job, offers, capacities, options, requestedStages, limit, frames, ct);
        if (exact.Solve(ref best)) return best;
        var speed = offers.OrderByDescending(x => x.ComputeBytesPerSecond).ThenByDescending(x => x.LinkBytesPerSecond).ToArray();
        var capacity = offers.OrderByDescending(x => x.MemoryBytes).ThenByDescending(x => x.LinkBytesPerSecond).ToArray();
        var network = offers.OrderByDescending(x => x.LinkBytesPerSecond).ThenBy(x => x.RoundTripSeconds).ToArray();
        var latency = offers.OrderBy(x => x.RoundTripSeconds).ThenByDescending(x => x.LinkBytesPerSecond).ToArray();
        var cached = offers.OrderBy(o => o.CachedRange?.Start ?? int.MaxValue).ToArray();
        int average = Math.Max(1, model.Layers / Math.Max(1, requestedStages));
        var mixed = offers.OrderBy(o => StageTiming.For(model, job, o, average, true, false,
            options, options.WireSeconds(o, o, model, job, false, frames), frames)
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
        var variable = limit >= 3 && requestedStages != 2 && (Variable(model) || job.CheckpointActivations || job.PhaseWeights)
            ? new VariableWork(model, job) : null;
        for (int n = requestedStages > 0 ? requestedStages : minimum; n <= (requestedStages > 0 ? requestedStages : limit); n++)
        {
            ct.ThrowIfCancellationRequested();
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
                    if (capacities.Select(ordering, n) is { } alternative) Consider(alternative);
                    else if (!Variable(model)) break;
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
        // With two stages, first and last capacities already determine every feasible cut.
        if (best == null && limit >= 3 && requestedStages != 2 && Variable(model) && options.SearchSteps > 0)
        {
            var sorted = offers.OrderBy(w => w.MemoryBytes).ThenBy(w => w.CacheLimitBytes).ToArray();
            var recovery = new CohortSearch(model, job, sorted, capacities, options.SearchSteps, ct);
            if (!recovery.CanCover()) return null;
            int end = requestedStages > 0 ? requestedStages : limit;
            for (int n = Math.Max(3, Math.Max(minimum, requestedStages)); n <= end; n++)
            {
                var group = buffer.AsSpan(0, n);
                if (recovery.Arrange(group) && Consider(group)) break;
            }
        }
        return best;

        bool Consider(ReadOnlySpan<WorkerOffer> workers) =>
            Balance(model, job, workers, options, frames, capacities, ref best, variable);

    }

    private static bool CanStoreOneCopy(TransformerShape model, Workload job, IReadOnlyList<WorkerOffer> offers)
    {
        if (offers[0].CacheLimitBytes == long.MaxValue) return true;
        long remaining = StoredBytes(model, job, new(0, model.Layers));
        foreach (var worker in offers)
        {
            if (worker.CacheLimitBytes >= remaining) return true;
            remaining -= Math.Max(0, worker.CacheLimitBytes);
        }
        return false;
    }

    public static long AttentionFileBytes(TransformerShape model, Workload job, LayerRange range) =>
        job.AttentionPageTokens == 0 ? 0 : AttentionLayout.For(model, range).FileBytes(range.Slice?.Local(model) ?? model, job);

    public static long DiskBytes(TransformerShape model, Workload job, LayerRange range) =>
        checked((job.PhaseWeights ? WeightPhasePlan.Measure(model, job, range).MinimumBytes :
            StoredBytes(model, job, range)) + ScratchBytes(model, job, range));

    private static long ScratchBytes(TransformerShape model, Workload job, LayerRange range)
    {
        checked
        {
            long scratch = AttentionFileBytes(model, job, range);
            if (range.Start == 0 && range.Slice is not { Index: > 0 })
                scratch += job.LeaderScratchBytes + job.LeaderTokenizerFileBytes + job.LeaderMediaFileBytes +
                    job.LeaderCodeFileBytes(model);
            return scratch + AdapterSpoolBytes(model, job, range);
        }
    }

    public static long AdapterSpoolBytes(TransformerShape model, Workload job, LayerRange range)
    {
        if (!job.SpoolAdapter || AdapterLayout.Empty(model, range)) return 0;
        checked
        {
            var local = job.Training && range.Slice is { Index: 0 } ? model : range.Slice?.Local(model) ?? model;
            // Four matrices per layer. Allow for escaped checkpoint names, the
            // shape and long offsets without building a JSON header at every probe.
            int root = Math.Max(model.LayerPrefix.Length, model.Hybrid?.Prefix.Length ?? 0);
            long header = 16 + (4L * range.Count) * (256 + 6L * root);
            return header + AdapterLayout.Elements(local, range, job.AdapterRank) * sizeof(float);
        }
    }

    /// <summary>Reserve any useful extra space only after the stage has a target.
    /// This keeps more matrices local without competing with other leases.</summary>
    public static long ReserveDisk(TransformerShape model, Workload job, LayerRange range, long available)
    {
        long minimum = DiskBytes(model, job, range);
        if (!job.PhaseWeights) return minimum;
        long complete = checked(StoredBytes(model, job, range) + ScratchBytes(model, job, range));
        return Math.Clamp(available, minimum, complete);
    }

    public static long ModelBytes(TransformerShape model, int sourceWeightBytes) =>
        StoredBytes(model, new(0, model.Layers), sourceWeightBytes, model.Tied);

    public static long StoredBytes(TransformerShape model, Workload job, LayerRange range) =>
        StoredBytes(model, range, job.SourceWeightBytes ?? job.WeightBytes, job.ReturnToEmbedding);

    private static long StoredBytes(TransformerShape model, LayerRange range, int sourceWeightBytes, bool reuseHead)
    {
        if (range.Slice is { } slice)
        {
            slice.Validate(model);
            return TensorStorage.Measure(model, sourceWeightBytes).Bytes(slice);
        }
        if (model.Hybrid != null) return model.Hybrid.Bytes(model, range, reuseHead);
        if (model.Storage != null) return model.Storage.Bytes(model, range, reuseHead);
        if (model.Gated != null) return model.Gated.Bytes(model, range);
        int copies = (range.Start == 0 ? 1 : 0) +
            (range.End == model.Layers && !reuseHead && !(range.Start == 0 && model.Tied) ? 1 : 0);
        return checked((model.BlockElements * range.Count + model.EmbeddingElements * copies +
            (range.Start == 0 ? model.PositionElements : 0) + (range.End == model.Layers ? model.FinalElements : 0))
            * sourceWeightBytes);
    }
}
