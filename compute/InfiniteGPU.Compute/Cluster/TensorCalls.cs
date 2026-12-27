using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Cluster;

/// <summary>One cursor per rank. A repeated region uses the same layer ordinals,
/// weights and selection, with a separate attention window for each later cycle.</summary>
public readonly record struct TensorLayer(int Index, int Cycle = 0)
{
    public TensorLayer Next(DecoderLoop? loop)
    {
        int next = Index + 1;
        if (loop == null || next != loop.End) return new(next, Cycle);
        return Cycle + 1 < loop.Cycles ? new(loop.Start, Cycle + 1) : new(next);
    }
}

/// <summary>Physical calls for a validated generation. Encoder rows are sent once to
/// attention ranks. Replaying a context also releases its previous sequence once.</summary>
public readonly record struct TensorCalls(long Leader, long Generated, long Chunks, long Releases,
    long Sources, int Layers, bool Conditional, bool Selective)
{
    public static bool NormalizedResidual(TransformerShape shape) =>
        shape.Residuals != null || shape.Gated != null || shape.Hybrid?.Geometry.SandwichNorm == true;

    public static bool LocalResidual(TransformerShape shape, Workload job) =>
        NormalizedResidual(shape) ||
        shape.Latent?.Loop != null || shape.Delta?.Streams != null ||
        job.WeightBytes == 2 && shape.StateSpace?.FloatResidual != true ||
        shape.CrossAttention is { Relative: null, PreNorm: false };

    private static int Phases(bool conditional, bool selective, TensorSlice rank) =>
        selective ? 2 : rank.Heads == 0 ? 1 : conditional ? 3 : 2;

    private static int Repeated(DecoderLoop? loop) => loop == null ? 0 : checked((loop.Cycles - 1) * loop.Length);

    public static int ExecutedLayers(TransformerShape shape) => checked(shape.Layers + Repeated(shape.Latent?.Loop));
    public static int ExecutedLayers(DecoderConfig config) => checked(config.NumHiddenLayers + Repeated(config.Latent?.Loop));

    public static int RouteCount(TransformerShape shape)
    {
        if (shape.Experts is not { } experts) return 0;
        int count = experts.Pattern.AsSpan().Count('e');
        if (shape.Latent?.Loop is { } loop)
            count = checked(count + (loop.Cycles - 1) * experts.Pattern.AsSpan(loop.Start, loop.Length).Count('e'));
        return count;
    }

    /// <summary>Keep attention output contributions in FP32 before a sparse router.
    /// Rounding each partial sum can move a token across a top-k decision boundary.</summary>
    public static bool WideAttention(TransformerShape shape, int layer) => shape.Experts?.Routed(layer) == true;

    /// <summary>Additional bytes per token sent by one attention rank on the return path.</summary>
    public static long AttentionExtraBytes(TransformerShape shape, Workload job)
    {
        if (job.WeightBytes == sizeof(float)) return 0;
        return checked((long)RouteCount(shape) * shape.Width * (sizeof(float) - job.WeightBytes));
    }

    public static int RowsPerPosition(DecoderConfig config, TensorSlice rank) =>
        checked(Phases(config.CrossAttention != null, config.StateSpace != null, rank) * ExecutedLayers(config));

    public long For(TensorSlice rank) => rank.Index == 0 ? Leader :
        checked(Chunks * Layers * Phases(Conditional, Selective, rank) + Releases +
            (rank.Heads == 0 ? 0 : Sources) + (rank.TokenCount == 0 ? 0 : Generated));

    public static TensorCalls Measure(ClusterJob job, GenerationUsage usage, long physicalCalls, long generated)
    {
        if (!job.TensorParallel || usage.PromptTokensBySequence is not { } prompts ||
            prompts.Length != job.DecoderSequences || usage.GeneratedTokens.Length != prompts.Length)
            throw new InvalidDataException("Missing tensor generation counters.");
        var shape = job.Model.Config.Shape;
        long releases = prompts.Length;
        for (int i = 0; i < prompts.Length; ++i)
            if (ContextReplay.For(shape, job.Workload, prompts[i], usage.GeneratedTokens[i]).Calls != 0) releases++;
        long sources = job.SourceCalls();
        long chunks = checked(physicalCalls - releases - sources);
        if (chunks < 1 || generated < 1) throw new InvalidDataException("Missing tensor generation steps.");
        int decisions = RouteCount(shape);
        long passes = RowsPerPosition(job.Model.Config, job.Layers[0].Slice!);
        long residuals = !LocalResidual(shape, job.Workload) ? 0 : shape.StateSpace != null ? shape.Layers : passes;
        long calls = checked(chunks * (2 + decisions + passes + residuals) + releases + sources);
        return new(calls, generated, chunks, releases, sources, ExecutedLayers(shape),
            shape.CrossAttention != null, shape.StateSpace != null);
    }

    internal static long MaximumFollower(ClusterJob job, TensorSlice rank)
    {
        long sources = job.SourceCalls();
        long releases = (job.MaximumReplay().Calls == 0 ? 1L : 2L) * job.DecoderSequences;
        long chunks = checked(job.MaximumGenerationCalls() - releases - sources);
        return new TensorCalls(0, job.MaximumOutputSteps(), chunks, releases, sources,
            ExecutedLayers(job.Model.Config), job.Model.Config.CrossAttention != null,
            job.Model.Config.StateSpace != null).For(rank);
    }
}
