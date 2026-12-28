using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Transport;

namespace InfiniteGPU.Node;

/// <summary>Track the assigned work. The isolated child measures its active compute time.</summary>
internal sealed class MeasuredStage(IDecoderStage inner, int initialVersion = 0) : IDecoderStage
{
    public StageDefinition Definition => inner.Definition;
    public DecoderTrainingProfile TrainingProfile => inner.TrainingProfile;
    public int Calls { get; private set; }
    // Tensor followers execute several projections per layer for every logical position. Bound the
    // physical rows even mid-chunk and report exactly one position after the complete reduction.
    public long Rows { get; private set; }
    public int RowsPerPosition => Definition.Layers.Slice is { Index: > 0 } slice
        ? TensorCalls.RowsPerPosition(Definition.Config, slice) : 1;
    public int Positions => Rows % RowsPerPosition == 0 ? checked((int)(Rows / RowsPerPosition)) :
        throw new InvalidDataException("Incomplete tensor pass.");
    public int Version { get; private set; } = initialVersion;

    public async ValueTask<DecoderReply> RunAsync(DecoderRequest request, CancellationToken cancellationToken)
    {
        if (request.Op is DecoderOp.Snapshot or DecoderOp.Restore || request.Checkpoint != null)
            throw new InvalidOperationException("Checkpoint access is reserved for the local participant.");
        var result = await inner.RunAsync(request, cancellationToken);
        if (request.Op is DecoderOp.Forward or DecoderOp.Decode or DecoderOp.TensorInput or DecoderOp.TensorTrainInput ||
            Definition.Layers.Slice is { Index: > 0 } && (request.Op is DecoderOp.TensorAttention or
                DecoderOp.TensorCrossAttention or DecoderOp.TensorFeedForward or DecoderOp.TensorStateParameters or
                DecoderOp.TensorStateStep || TensorTraining.Phases.For(Definition.Config).Forward(request.Op)))
            Rows = checked(Rows + (request.Tokens?.Length ??
                request.Activations!.Length / DecoderPayload.InputWidth(Definition.Config, request.Op)));
        Calls++;
        Version = result.Version;
        return result;
    }

    // The participant owns the native stage, including the final local snapshot after collective completion.
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
