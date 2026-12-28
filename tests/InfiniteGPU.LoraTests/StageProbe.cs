using InfiniteGPU.Compute.Execution;

namespace InfiniteGPU.LoraTests;

/// <summary>Counts overlap exclusively in the data plane. Prepare, commit and snapshots are excluded.</summary>
internal sealed class PipelineProbe
{
    private readonly object _gate = new();
    private int _forward, _backward;
    public int Peak { get; private set; }
    public int Mixed { get; private set; }
    public int Frames { get; private set; }
    public int PackedSequences { get; private set; }
    public int MaxTokens { get; private set; }
    public int Active => _forward + _backward;
    public void Observe(DecoderRequest command, bool first, int delta)
    {
        lock (_gate)
        {
            var op = command.Op;
            if (first && op == DecoderOp.Forward && delta > 0)
            {
                Frames++;
                PackedSequences += command.SequenceLengths?.Length ?? 0;
                MaxTokens = Math.Max(MaxTokens, command.Tokens!.Length);
            }
            if (op == DecoderOp.Forward) _forward += delta;
            else if (op is DecoderOp.Backward or DecoderOp.Loss) _backward += delta;
            else return;
            if (delta > 0 && _forward > 0 && _backward > 0) Mixed++;
            Peak = Math.Max(Peak, Active);
        }
    }

    public void Clear()
    {
        if (Active != 0) throw new InvalidOperationException("A previous command is still running.");
        Frames = PackedSequences = MaxTokens = Peak = Mixed = 0;
    }
}

internal sealed class StageProbe(IDecoderStage inner, PipelineProbe probe) : IDecoderStage
{
    private int _running;
    internal Func<DecoderRequest, CancellationToken, Task>? Before { get; set; }
    internal bool DisableGradients { get; set; }
    public StageDefinition Definition => inner.Definition;
    public DecoderTrainingProfile TrainingProfile { get; internal set; } = inner.TrainingProfile;

    public async ValueTask<DecoderReply> RunAsync(DecoderRequest request, CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
            throw new InvalidOperationException("Concurrent commands on one stage.");
        probe.Observe(request, Definition.First, 1);
        try
        {
            if (Before is { } hook) await hook(request, cancellationToken);
            if (DisableGradients && request.Op is DecoderOp.Forward or DecoderOp.Backward or DecoderOp.Loss)
            {
                // This probe wraps the in-process stage, which is idle and executes
                // synchronously. A thread-local no-grad scope must never cross await.
                using var disabled = TorchSharp.torch.no_grad();
                var call = inner.RunAsync(request, cancellationToken);
                if (!call.IsCompleted) throw new InvalidOperationException("Expected a synchronous local stage.");
                var reply = call.GetAwaiter().GetResult();
                if (TorchSharp.torch.is_grad_enabled())
                    throw new InvalidOperationException("Training leaked its gradient mode to the caller.");
                return reply;
            }
            return await inner.RunAsync(request, cancellationToken);
        }
        finally
        {
            probe.Observe(request, Definition.First, -1);
            Volatile.Write(ref _running, 0);
        }
    }
    public ValueTask DisposeAsync() => inner.DisposeAsync();
}
