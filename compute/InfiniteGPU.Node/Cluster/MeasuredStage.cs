using InfiniteGPU.Compute.Execution;

namespace InfiniteGPU.Node;

/// <summary>Track the assigned work. The isolated child measures its active compute time.</summary>
internal sealed class MeasuredStage(IDecoderStage inner, int initialVersion = 0) : IDecoderStage
{
    public StageDefinition Definition => inner.Definition;
    public int Calls { get; private set; }
    public int Positions { get; private set; }
    public int Version { get; private set; } = initialVersion;

    public async ValueTask<DecoderReply> RunAsync(DecoderRequest request, CancellationToken cancellationToken)
    {
        if (request.Op is DecoderOp.Snapshot or DecoderOp.Restore || request.Checkpoint != null)
            throw new InvalidOperationException("Checkpoint access is reserved for the local participant.");
        var result = await inner.RunAsync(request, cancellationToken);
        if (request.Op is DecoderOp.Forward or DecoderOp.Decode)
            Positions = checked(Positions + (request.Tokens?.Length ?? request.Activations!.Length / Definition.Config.StateWidth));
        Calls++;
        Version = result.Version;
        return result;
    }

    // The participant owns the native stage, including the final local snapshot after collective completion.
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
