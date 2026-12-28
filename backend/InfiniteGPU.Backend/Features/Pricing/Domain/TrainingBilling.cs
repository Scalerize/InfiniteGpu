using InfiniteGPU.Runtime;

namespace InfiniteGPU.Backend.Features.Pricing.Domain;

/// <summary>Remote training needs both an eligible runtime and a priced, verifiable path.
/// A faster inference engine, or a local CUDA probe, grants neither on the network.</summary>
internal static class TrainingBilling
{
    private const TrainingCapabilities Regions = TrainingCapabilities.Forward | TrainingCapabilities.Backward;
    private const TrainingCapabilities Step = Regions | TrainingCapabilities.Reduction |
        TrainingCapabilities.WeightUpdate | TrainingCapabilities.Checkpoint;

    internal static bool AllowsRegion(Processor processor, string? phase)
    {
        return phase switch
        {
            "inference" => processor is Processor.Cpu or Processor.Gpu or Processor.Npu,
            "forward" => TrainingPhasePolicy.Allows(processor, TrainingCapabilities.Forward, TrainingCapabilities.Forward),
            "backward" => TrainingPhasePolicy.Allows(processor, TrainingCapabilities.Backward, TrainingCapabilities.Backward),
            _ => false
        };
    }

    // A region quote covers either logical phase, even when only one can accelerate.
    internal static bool MayQuoteRegion(Processor processor, bool training) =>
        training ? AllowsRegion(processor, "forward") || AllowsRegion(processor, "backward") :
            AllowsRegion(processor, "inference");

    // ONNX and LoRA currently sell complete training steps, not detached phases.
    internal static bool AllowsStep(Processor processor, string? source)
    {
        var supported = (processor, source) switch
        {
            (Processor.Cpu, "onnx" or "language") => Step,
            _ => TrainingCapabilities.None
        };
        return TrainingPhasePolicy.Allows(processor, supported, TrainingCapabilities.Forward) &&
            TrainingPhasePolicy.Allows(processor, supported, TrainingCapabilities.Backward) &&
            TrainingPhasePolicy.Allows(processor, supported, TrainingCapabilities.Reduction) &&
            TrainingPhasePolicy.Allows(processor, supported, TrainingCapabilities.WeightUpdate) &&
            TrainingPhasePolicy.Allows(processor, supported, TrainingCapabilities.Checkpoint);
    }

    internal static Processor PricedDevice(FrozenPrice price) => price.Profile switch
    {
        "cpu" or "memory" when price.VideoBytes == 0 => Processor.Cpu,
        "gpu" when price.VideoBytes > 0 => Processor.Gpu,
        "unified" when price.VideoBytes == 0 => Processor.Npu,
        _ => Processor.Unverified
    };

    internal static bool ValidMeter(FrozenPrice price, Meter meter)
    {
        var device = meter.Engine switch
        {
            "cpu" => Processor.Cpu, "gpu" => Processor.Gpu, "npu" => Processor.Npu,
            _ => Processor.Unverified
        };
        if (price.RegionPhase != null || meter.RegionPhase != null || meter.VerifiedRegionOutputs)
        {
            if (meter.RegionPhase is not ("forward" or "backward") || meter.Phase != "inference" ||
                !meter.VerifiedRegionOutputs || price.RegionPhase != meter.RegionPhase ||
                price.Limit != 1 || meter.Effort != 1 || meter.Input != 0 || meter.Output != 0 ||
                meter.ActiveSeconds <= 0 || meter.RamBytes <= 0 || meter.RamBytes > price.RamBytes ||
                price.Unit != "item" || price.TrainingSource != null || !AllowsRegion(device, meter.RegionPhase))
                return false;
            if (meter.PortableProfile != null)
                return meter.PortableProfile == WorkerEngineProfileDto.PortableRegionProfile &&
                    PricedDevice(price) == Processor.Cpu &&
                    (device == Processor.Cpu ? meter.VideoBytes == 0 && !meter.Shared :
                        meter.Shared && meter.VideoBytes is > 0 and <= RegionProgramLimits.TensorBytes &&
                        meter.VideoBytes <= meter.RamBytes);
            return device == PricedDevice(price) && (device switch
            {
                Processor.Cpu => meter.VideoBytes == 0 && !meter.Shared,
                Processor.Gpu => meter.VideoBytes > 0 && meter.VideoBytes <= price.VideoBytes && !meter.Shared,
                Processor.Npu => meter.VideoBytes > 0 && meter.VideoBytes <= price.RamBytes && meter.Shared,
                _ => false
            });
        }

        // A tensor-partitioned ONNX run can have CPU preparation leases before its stages.
        // UsefulWork splits the same compile pool for inference and training.
        if (meter.Phase == "compile")
            return device == Processor.Cpu && meter.VideoBytes == 0 && !meter.Shared && meter.PortableProfile == null &&
                meter.Input == 0 && meter.Output == 0 && (price.Unit == "item" && price.TrainingSource == null ||
                    price.Unit == "step" && price.TrainingSource == "onnx" && PricedDevice(price) == Processor.Cpu &&
                    AllowsStep(Processor.Cpu, "onnx"));

        var onnx = meter.Phase is "training" or "training-stage" or "training-step" or "training-aggregate";
        if (price.Unit != "step") return !onnx && price.TrainingSource == null;
        var decoder = price.TrainingSource == "language" && meter.Phase == "language-stage";
        // A frozen decoder projection can report video-memory usage. This is diagnostic
        // only. The accepted CPU profile has no video allowance and pays no GPU premium.
        return (decoder || onnx && price.TrainingSource == "onnx") &&
            device == PricedDevice(price) && AllowsStep(device, decoder ? "language" : "onnx") &&
            meter.PortableProfile == null && !meter.Shared && meter.VideoBytes >= 0 &&
            (decoder || meter.VideoBytes == 0);
    }
}
