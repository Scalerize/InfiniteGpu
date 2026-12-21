using System.Diagnostics;
using InfiniteGPU.Compute.Execution;

namespace InfiniteGPU.Node;

/// <summary>Only the active runtime is metered. Waiting for inputs, downloads and peer setup are excluded.</summary>
internal sealed class MeasuredStage(IDecoderStage inner) : IDecoderStage
{
    public StageDefinition Definition => inner.Definition;
    private long _ticks;
    public long DurationTicks => Stopwatch.GetElapsedTime(0, _ticks).Ticks;
    public int Calls { get; private set; }
    public int Positions { get; private set; }
    public int Version { get; private set; }

    internal async Task RestoreAsync(int version, byte[] weights, CancellationToken ct)
    {
        var restored = await inner.RunAsync(new DecoderRequest(DecoderOp.Restore, Guid.NewGuid(), Version: version,
            Checkpoint: weights), ct);
        Version = restored.Version;
    }

    internal async Task<byte[]> SaveAsync(CancellationToken ct)
    {
        var response = await inner.RunAsync(new DecoderRequest(DecoderOp.Snapshot, Guid.NewGuid(), Version: Version), ct);
        return response.Checkpoint ?? throw new InvalidDataException("Missing trained weights.");
    }

    public async ValueTask<DecoderReply> RunAsync(DecoderRequest request, CancellationToken cancellationToken)
    {
        if (request.Op is DecoderOp.Snapshot or DecoderOp.Restore || request.Checkpoint != null)
            throw new InvalidOperationException("Checkpoint access is reserved for the local participant.");
        var start = Stopwatch.GetTimestamp();
        var result = await inner.RunAsync(request, cancellationToken);
        _ticks += Stopwatch.GetTimestamp() - start;
        if (request.Op is DecoderOp.Forward or DecoderOp.Decode)
            Positions = checked(Positions + (request.Tokens?.Length ?? request.Activations!.Length / Definition.Config.HiddenSize));
        Calls++;
        Version = result.Version;
        return result;
    }

    // The participant owns the native stage, including the final local snapshot after collective completion.
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
