namespace InfiniteGPU.Runtime;

/// <summary>Capabilities are explicit. An inference provider starts with no training permissions.</summary>
[Flags]
public enum TrainingCapabilities
{
    None = 0,
    Forward = 1,
    Backward = 2,
    Reduction = 4,
    WeightUpdate = 8,
    Checkpoint = 16
}

public static class TrainingPhasePolicy
{
    private const TrainingCapabilities Known = TrainingCapabilities.Forward | TrainingCapabilities.Backward |
        TrainingCapabilities.Reduction | TrainingCapabilities.WeightUpdate | TrainingCapabilities.Checkpoint;

    // Qualifying an accelerator for inference never qualifies its gradients, its
    // reductions, or an optimizer. A capability check always covers a single phase.
    public static bool Allows(Processor processor, TrainingCapabilities available, TrainingCapabilities phase) =>
        Declares(available, phase) && (processor == Processor.Cpu ||
            processor is Processor.Gpu or Processor.Npu &&
            phase is TrainingCapabilities.Forward or TrainingCapabilities.Backward);

    /// <summary>Validate a phase declaration only. This does not qualify a processor for execution.</summary>
    public static bool Declares(TrainingCapabilities available, TrainingCapabilities phase) =>
        (available & ~Known) == 0 &&
        (phase is TrainingCapabilities.Forward or TrainingCapabilities.Backward or TrainingCapabilities.Reduction or
            TrainingCapabilities.WeightUpdate or TrainingCapabilities.Checkpoint) &&
        (available & phase) == phase;

    public static bool AllowsRegion(IRegionBackend backend, TensorRegion region)
    {
        if (!AllowsRegion(backend, region.Phase)) return false;
        if (region.Phase == RegionPhase.Inference || backend.Target.Processor == Processor.Cpu) return true;
        if (!region.Values.All(static v => v.Type == InfiniteGPU.Compute.Operators.ScalarType.Float32)) return false;
        RegionWork.Estimate(region, out var work);
        return backend.TrainingTimings?.Covers(region.Phase == RegionPhase.Forward ? "forward" : "backward",
            backend.Target.Processor == Processor.Gpu ? "gpu" : "npu", work) == true;
    }

    public static bool AllowsRegion(IRegionBackend backend, RegionPhase phase) => phase switch
    {
        RegionPhase.Inference => backend.Target.Processor is Processor.Cpu or Processor.Gpu or Processor.Npu,
        RegionPhase.Forward => Allows(backend.Target.Processor, backend.Training, TrainingCapabilities.Forward) &&
            (backend.Target.Processor == Processor.Cpu || backend.TrainingTimings is { Valid: true, Forward: not null }),
        RegionPhase.Backward => Allows(backend.Target.Processor, backend.Training, TrainingCapabilities.Backward) &&
            (backend.Target.Processor == Processor.Cpu || backend.TrainingTimings is { Valid: true, Backward: not null }),
        _ => false
    };
}
