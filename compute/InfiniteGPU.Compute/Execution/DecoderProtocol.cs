using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Execution;

public sealed record StageDefinition(DecoderConfig Config, Workload Workload, LayerRange Layers)
{
    public bool First => Layers.Start == 0;
    public bool Last => Layers.End == Config.NumHiddenLayers;
    public bool Projects => Workload.ReturnToEmbedding ? First : Last;
    [System.Text.Json.Serialization.JsonIgnore]
    public long PeakBytes => PipelinePlanner.EstimateBytes(Config.Shape, Workload, Layers);
    public void Validate(long availableBytes)
    {
        Config.Validate();
        if (PeakBytes > availableBytes)
            throw new InvalidOperationException("The selected stage does not fit the local memory budget.");
    }
}

public enum DecoderOp : byte
{
    Decode = 1, Project, Release, Forward, Loss, Backward, Prepare, Commit, Abort, Snapshot, Restore
}

/// <summary>
/// Commands are scoped to a session and model version. Decode and Project use Position as a token offset.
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
    public const int MaxPackedSequences = 256;
    // Keep an explicit block-diagonal FP32 attention mask below one MiB per live forward graph.
    // Ordinary long sequences use native causal attention without this additional cap.
    public const int MaxPackedTokens = 512;

    public void ValidatePacking()
    {
        if (SequenceLengths is not { } lengths) return;
        if (Op != DecoderOp.Forward || Checkpoint != null || lengths.Length is < 2 or > MaxPackedSequences ||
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
}

public sealed record DecoderReply(int Version = 0, float[]? Activations = null, int TokenId = -1,
    float Score = 0, double Loss = 0, double SquaredNorm = 0, byte[]? Checkpoint = null);

public interface IDecoderStage : IAsyncDisposable
{
    StageDefinition Definition { get; }
    ValueTask<DecoderReply> RunAsync(DecoderRequest request, CancellationToken cancellationToken);
}
