using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Transport;

namespace InfiniteGPU.Compute.Cluster;

/// <summary>Wire contract for a tensor-parallel decoder update. Each rank computes only its
/// attention heads and intermediate channels. The input rank owns the single canonical adapter,
/// including output rows used on remote ranks. The vocabulary and labels stay on that rank.</summary>
public static partial class TensorTraining
{
    // One column of each B and one row of each A travel together. Even a one-token chunk can
    // use the minimum 1 MiB transport. Larger adapters use several bounded tiles per layer.
    private const int MaximumElements = ((1 << 20) - DecoderPayload.FrameOverhead) / sizeof(float);

    public static bool Supports(TransformerShape model) =>
        model is { Delta: null, Latent: null, CrossAttention: null, Experts: null } &&
        model.Hybrid is null or { Feedback: null, Geometry.Axial: false } && Columns(model) <= MaximumElements;

    public static bool Supports(TransformerShape model, Workload job) =>
        !job.Training || job.TrainingOnly && Supports(model);

    /// <summary>A pair of sums per layer with an explicit adjoint. A selective mixer only
    /// joins the identity after its second projection. No recurrent state crosses the wire.</summary>
    public readonly record struct Phases(DecoderOp First, DecoderOp Second, DecoderOp BackwardFirst,
        DecoderOp BackwardSecond, bool FirstResidual)
    {
        public static Phases For(DecoderConfig model) => model.StateSpace != null
            ? new(DecoderOp.TensorTrainStateParameters, DecoderOp.TensorTrainStateStep,
                DecoderOp.TensorBackwardStateParameters, DecoderOp.TensorBackwardStateStep, false)
            : new(DecoderOp.TensorTrainAttention, DecoderOp.TensorTrainFeedForward,
                DecoderOp.TensorBackwardAttention, DecoderOp.TensorBackwardFeedForward, true);

        public bool IncludesFirst(TensorSlice slice) => !FirstResidual || slice.Heads != 0;
        public bool Forward(DecoderOp op) => op == First || op == Second;
        public bool Backward(DecoderOp op) => op == BackwardFirst || op == BackwardSecond;
    }

    // Each reduced branch already has a private input on every participating rank.
    // Replay uses those local boundaries and never repeats a collective on the wire.
    public static bool Replays(TransformerShape model, Workload job, int layer) =>
        job.CheckpointActivations && (job.CheckpointPattern is { } pattern ? pattern[layer] == 'r' : layer + 1 < model.Layers);

    internal static int RetainedLayers(TransformerShape model, Workload job) =>
        !job.CheckpointActivations ? model.Layers : job.CheckpointPattern is { } pattern ? pattern.AsSpan().Count('k') : 1;

    public static bool OwnsCheckpoint(StageDefinition stage) => OwnsCheckpoint(stage.Workload, stage.Layers);

    public static bool OwnsCheckpoint(Workload work, LayerRange layers) =>
        work.Training && layers.Slice is not { Index: > 0 };

    public static bool Synchronizes(TransformerShape model, TensorSlice slice) =>
        model.StateSpace != null || slice.Heads != 0 && slice.Heads < model.Heads;

    // Both ranks must choose the same tile boundaries even when successive layers
    // use different operators. The largest logical adapter sets the row count.
    private static long Columns(TransformerShape model) =>
        model.StateSpace != null ? 2L * model.Width + 3L * model.Expansion :
        Math.Max(2L * model.Width + model.QueryWidth + model.KeyValueWidth,
            model.Hybrid?.Geometry.Operators.Contains('c') == true ? 6L * model.Width : 0);

    private static int TileRows(TransformerShape model) => checked((int)(MaximumElements / Columns(model)));

    public static int Tiles(TransformerShape model, int rank) =>
        checked(model.Layers * (1 + (rank - 1) / TileRows(model)));

    public static long TileBytes(TransformerShape model, int rank) =>
        checked(Columns(model) * Math.Min(TileRows(model), rank) * sizeof(float));

    public static long GradientElements(TransformerShape model, int rank, TensorSlice slice) =>
        !Synchronizes(model, slice) ? 0 :
            AdapterLayout.Elements(slice.Local(model), new LayerRange(0, model.Layers), rank);

    public static int Passes(TransformerShape model, TensorSlice slice) =>
        checked((model.StateSpace == null && slice.Heads == 0 ? 1 : 2) * model.Layers);

    public static int CallsPerFrame(TransformerShape model, Workload work, TensorSlice slice)
    {
        int passes = Passes(model, slice);
        // Embedding, final normalization and objective live on the leader. A post-projection
        // normalization also needs the derivative of the reduced sum before broadcasting it.
        if (slice.Index != 0) return checked(2 * passes);
        int residuals = model.StateSpace != null ? model.Layers : passes;
        return checked(3 + 2 * passes + residuals * ((TensorCalls.LocalResidual(model, work) ? 1 : 0) +
            (TensorCalls.NormalizedResidual(model) ? 1 : 0)));
    }

    public static int CallsPerStep(TransformerShape model, Workload work, TensorSlice slice) =>
        checked(2 + (Synchronizes(model, slice) ? 2 * Tiles(model, work.AdapterRank) : 0));

    public static long Calls(TransformerShape model, Workload work, TensorSlice slice, long frames, long steps) =>
        checked(frames * CallsPerFrame(model, work, slice) + steps * CallsPerStep(model, work, slice));

    // Both directions carry a forward and a backward hidden state per local projection.
    // LoRA gradients make one additional round trip per optimizer step, never per token.
    public static long WireElements(TransformerShape model, Workload work, TensorSlice slice, long positions, long steps) =>
        checked(2L * positions * (model.StateSpace is { } state
            ? ((long)model.Width + state.Projected) * model.Layers : (long)model.Width * Passes(model, slice)) +
            steps * GradientElements(model, work.AdapterRank, slice));

    public static long PackedBytes(TransformerShape model, TensorSlice slice, long positions, long sequences) =>
        model.StateSpace == null && slice.Heads == 0 ? 0 :
            checked(Math.Min(positions, sequences) * sizeof(int) * model.Layers);

    /// <summary>Both directions of a training link, without protocol framing. During planning
    /// the input rows are unknown: reserve full-precision values and up to one length per token.
    /// Once the peers have joined, only mandatory bytes can rule out a relay. Compression is
    /// lossless and a frame with one sequence can omit the length vector completely.</summary>
    public static long LinkBytes(TransformerShape model, Workload job, TensorSlice slice, long positions,
        long steps, bool estimate) => checked(
        2 * WireElements(model, job, slice, positions, steps) * (estimate ? sizeof(float) : job.WeightBytes) +
        (estimate ? PackedBytes(model, slice, positions, positions) : 0));

    public static long MeasureFrames(ClusterJob job, int steps, int progress, WorkerResult leader)
    {
        var model = job.Model.Config.Shape;
        var rank = job.Layers[0].Slice!;
        long variable = leader.Calls - (long)steps * CallsPerStep(model, job.Workload, rank);
        int perFrame = CallsPerFrame(model, job.Workload, rank);
        long frames = variable / perFrame;
        if (progress != steps || steps < 1 || steps > job.MaxTrainingSteps || variable % perFrame != 0 ||
            frames < steps || frames > (long)steps * job.SequencesPerStep || leader.TokenCount < frames ||
            leader.TokenCount > frames * job.Workload.ChunkTokens || leader.Usage != null)
            throw new InvalidDataException("Incomplete tensor optimizer step.");
        return frames;
    }
}
