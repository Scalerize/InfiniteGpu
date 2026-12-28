using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Execution;

public sealed record StageDefinition(DecoderConfig Config, Workload Workload, LayerRange Layers)
{
    public bool First => Layers.Start == 0 && Layers.Slice is not { Index: > 0 };
    public bool Last => Layers.End == Config.NumHiddenLayers && Layers.Slice is not { Index: > 0 };
    public bool Projects => Layers.Slice is { TokenCount: > 0 } ||
        (Workload.ReturnToEmbedding || Config.Hybrid?.Feedback != null ? First : Last);
    [System.Text.Json.Serialization.JsonIgnore]
    public long PeakBytes => PipelinePlanner.EstimateBytes(Config.Shape, Workload, Layers);
    public void Validate(long availableBytes)
    {
        Config.Validate();
        if (Config.CrossAttention is { HistoryTokens: > 0 } source && Config.Generation is { } generation &&
            (source.AutomaticPrefix != null || generation.Languages is { Count: > 0 }) && !First && Projects)
            throw new InvalidDataException("A variable prefix requires local history filtering.");
        if (PeakBytes > availableBytes)
            throw new InvalidOperationException("The selected stage does not fit the local memory budget.");
        if (Workload.CheckpointPattern is { } pattern)
        {
            var group = pattern.AsSpan(Layers.Start, Layers.Count);
            int keep = group.IndexOf('k');
            if (keep < 0 || group[keep..].Contains('r'))
                throw new InvalidDataException("A stage must retain one contiguous final group.");
        }
    }
}

public enum DecoderOp : byte
{
    Decode = 1, Project, Release, Forward, Loss, Backward, Prepare, Commit, Abort, Snapshot, Restore, Source, Revisit,
    TensorInput, TensorAttention, TensorFeedForward, TensorResidual, TensorOutput, TensorRoute, TensorProject,
    TensorCrossAttention, TensorStateParameters, TensorStateStep,
    TensorTrainInput, TensorTrainAttention, TensorTrainFeedForward, TensorTrainResidual, TensorTrainOutput,
    TensorBackwardAttention, TensorBackwardFeedForward, TensorBackwardResidual, TensorReadGradient, TensorWriteGradient,
    TensorTrainStateParameters, TensorTrainStateStep, TensorBackwardStateStep, TensorBackwardStateParameters
}

/// <summary>
/// Commands are scoped to a session and model version. Decode and Project use Position as a token offset.
/// Source uses Position as the first encoder row. Each stage projects these rows once into its own memory.
/// Forward, Loss and Backward reuse it as a zero-based microbatch index. Prepare and Commit carry the
/// microbatch count (zero means one for compatibility). On Loss, StepSize carries the supervised token
/// fraction to multiply into the gradient (zero means one). Only Commit applies a learning rate.
/// A packed Forward carries the lengths of its independent causal segments. Input and target token
/// arrays omit the last and first token of each original sequence, respectively.
/// </summary>
public sealed record DecoderRequest(DecoderOp Op, Guid Session, int Position = 0, int Version = 0,
    int[]? Tokens = null, float[]? Activations = null, double StepSize = 0, byte[]? Checkpoint = null,
    int[]? SequenceLengths = null, bool SkipProjection = false)
{
    // Only the leader adds grid coordinates to the hidden states of a projected-media prompt.
    public int[]? RotaryPositions { get; init; }
    // Layer-local row addresses, indexed attention groups, or the sparse expert ids
    // followed by their FP32 scores. Token IDs stay on the embedding worker.
    public int[]? LookupRows { get; init; }

    // All chunks of an extended-context prefill use the same frequency table.
    public bool ExtendedContext { get; init; }

    public const int MaxPackedSequences = 256;
    // Keep an explicit block-diagonal FP32 attention mask below one MiB per live forward graph.
    // Ordinary long sequences use native causal attention without this additional cap.
    public const int MaxPackedTokens = 512;

    public void ValidatePacking()
    {
        if (Op == DecoderOp.Revisit && (Position < 0 || Activations is not { Length: > 0 } || Tokens != null ||
            SkipProjection || StepSize != 0 || Checkpoint != null || SequenceLengths != null || RotaryPositions != null ||
            LookupRows != null || ExtendedContext))
            throw new InvalidDataException("A repeated decoder pass accepts only hidden states.");
        if (LookupRows != null && (Op is not (DecoderOp.Decode or DecoderOp.Forward or DecoderOp.TensorFeedForward or DecoderOp.TensorAttention) ||
            Tokens != null || Checkpoint != null || Activations is not { Length: > 0 } || LookupRows.Length == 0 ||
            Op == DecoderOp.TensorFeedForward && LookupRows.Length % 2 != 0))
            throw new InvalidDataException("Unexpected lookup addresses.");
        if (Op == DecoderOp.Source && (Position < 0 || Tokens != null || Checkpoint != null ||
            SkipProjection || StepSize != 0 || SequenceLengths != null || RotaryPositions != null || ExtendedContext))
            throw new InvalidDataException("Unexpected encoder activation metadata.");
        if (ExtendedContext && (Op is not (DecoderOp.Decode or DecoderOp.TensorAttention or DecoderOp.TensorInput) ||
            RotaryPositions != null || Checkpoint != null))
            throw new InvalidDataException("Unexpected context extension.");
        if (RotaryPositions != null)
        {
            if (Op is not (DecoderOp.Decode or DecoderOp.TensorAttention) || Tokens != null || SequenceLengths != null || Position < 0)
                throw new InvalidDataException("Unexpected rotary coordinates.");
            ValidatePositions(RotaryPositions, Activations, Checkpoint);
        }
        if (SequenceLengths is not { } lengths) return;
        if (Op is not (DecoderOp.Forward or DecoderOp.TensorTrainInput or DecoderOp.TensorTrainAttention or
                DecoderOp.TensorTrainStateParameters) ||
            Checkpoint != null || lengths.Length is < 2 or > MaxPackedSequences ||
            (Tokens is null) == (Activations is null))
            throw new InvalidDataException("Invalid causal segment list.");
        long count = 0;
        foreach (var length in lengths)
        {
            if (length <= 0) throw new InvalidDataException("Empty causal segment.");
            count += length;
        }
        if (count > MaxPackedTokens || (Tokens != null ? count != Tokens.Length :
            Activations!.Length == 0 || Activations.Length % count != 0))
            throw new InvalidDataException("Causal segment lengths do not match the payload.");
    }

    internal static void ValidatePositions(int[]? positions, float[]? hidden, byte[]? checkpoint)
    {
        if (positions == null) return;
        if (checkpoint != null || hidden is not { Length: > 0 } || positions.Length == 0 ||
            positions.Length % 3 != 0 || hidden.Length % (positions.Length / 3) != 0)
            throw new InvalidDataException("Rotary coordinates do not match the activation rows.");
    }
}

public sealed record DecoderReply(int Version = 0, float[]? Activations = null, int TokenId = -1,
    float Score = 0, double Loss = 0, double SquaredNorm = 0, byte[]? Checkpoint = null)
{
    public int[]? RotaryPositions { get; init; }
    // Layer-local row addresses or the leader's TensorRoute decision, in request format.
    public int[]? LookupRows { get; init; }
}

public interface IDecoderStage : IAsyncDisposable
{
    StageDefinition Definition { get; }
    DecoderTrainingProfile TrainingProfile => default;
    ValueTask<DecoderReply> RunAsync(DecoderRequest request, CancellationToken cancellationToken);
}
