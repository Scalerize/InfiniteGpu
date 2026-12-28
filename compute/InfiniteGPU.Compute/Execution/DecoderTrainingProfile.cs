using InfiniteGPU.Runtime;

namespace InfiniteGPU.Compute.Execution;

/// <summary>Local permissions for a decoder participant. Inference and cleanup never imply training permission.</summary>
public readonly struct DecoderTrainingProfile(Processor owner, TrainingCapabilities phases)
{
    private const TrainingCapabilities Adapter = TrainingCapabilities.Forward | TrainingCapabilities.Backward |
        TrainingCapabilities.Reduction | TrainingCapabilities.WeightUpdate | TrainingCapabilities.Checkpoint;
    private readonly bool _localCuda;

    public Processor Owner { get; } = owner;
    public TrainingCapabilities Phases { get; } = phases;

    public static DecoderTrainingProfile Cpu(StageDefinition definition) =>
        definition.Workload.Training ? new(Processor.Cpu, Adapter) : default;

    // This permission stays inside the native CLI stage that ran the local CUDA check.
    // No serialized capability, remote stage or marketplace offer can set this flag.
    private DecoderTrainingProfile(bool localCuda) : this(Processor.Gpu, Adapter) => _localCuda = localCuda;
    internal static DecoderTrainingProfile QualifiedLocalCuda() => new(true);

    public bool Allows(TrainingCapabilities phase) =>
        _localCuda ? TrainingPhasePolicy.Declares(Phases, phase) : TrainingPhasePolicy.Allows(Owner, Phases, phase);

    internal void RequireStep()
    {
        Require(TrainingCapabilities.Forward);
        Require(TrainingCapabilities.Backward);
        Require(TrainingCapabilities.Reduction);
        Require(TrainingCapabilities.WeightUpdate);
        Require(TrainingCapabilities.Checkpoint);
    }

    internal void Require(TrainingCapabilities phase)
    {
        if (!Allows(phase)) throw new NotSupportedException($"The decoder cannot execute the {phase} training phase.");
    }

    public void Require(DecoderOp operation)
    {
        var permission = Phase(operation);
        if (permission != TrainingCapabilities.None) Require(permission);
    }

    internal static TrainingCapabilities Phase(DecoderOp operation) => operation switch
    {
        DecoderOp.Forward or DecoderOp.TensorTrainInput or DecoderOp.TensorTrainAttention or
            DecoderOp.TensorTrainFeedForward or DecoderOp.TensorTrainResidual or DecoderOp.TensorTrainOutput or
            DecoderOp.TensorTrainStateParameters or DecoderOp.TensorTrainStateStep => TrainingCapabilities.Forward,
        DecoderOp.Loss or DecoderOp.Backward or DecoderOp.TensorBackwardAttention or DecoderOp.TensorBackwardFeedForward or
            DecoderOp.TensorBackwardResidual or DecoderOp.TensorBackwardStateStep or
            DecoderOp.TensorBackwardStateParameters => TrainingCapabilities.Backward,
        DecoderOp.Prepare or DecoderOp.TensorReadGradient or DecoderOp.TensorWriteGradient => TrainingCapabilities.Reduction,
        DecoderOp.Commit => TrainingCapabilities.WeightUpdate,
        DecoderOp.Snapshot or DecoderOp.Restore => TrainingCapabilities.Checkpoint,
        DecoderOp.Decode or DecoderOp.Project or DecoderOp.Release or DecoderOp.Abort or DecoderOp.Source or
            DecoderOp.Revisit or DecoderOp.TensorInput or DecoderOp.TensorAttention or DecoderOp.TensorFeedForward or
            DecoderOp.TensorResidual or DecoderOp.TensorOutput or DecoderOp.TensorRoute or DecoderOp.TensorProject or
            DecoderOp.TensorCrossAttention or DecoderOp.TensorStateParameters or DecoderOp.TensorStateStep => TrainingCapabilities.None,
        _ => throw new InvalidDataException("Unknown decoder operation.")
    };
}
