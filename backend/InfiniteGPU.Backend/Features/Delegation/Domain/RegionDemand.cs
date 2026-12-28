using System.Text.Json;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Backend.Features.Delegation.Domain;

/// <summary>Server-only placement facts. The accepted price remains the upper bound on every attempt.</summary>
internal sealed record RegionDemand(KernelProfileDto? Profile, long Ram, long SourceBytes, long InputBytes,
    long TransferBytes, RegionWorkload Work)
{
    internal bool IsTraining => Work.Phase is "forward" or "backward";

    // The operator counts are hints, never authorization by themselves. A desktop
    // worker must have verified the same phase, chip and every requested family.
    internal bool Qualified(HardwareCapabilitiesDto hardware, Processor processor)
    {
        if (!IsTraining || !TrainingBilling.AllowsRegion(processor, Work.Phase) || !hardware.LogicalRegionPhases)
            return false;
        if (hardware is { DeviceKind: ClientDeviceKind.Phone, Engines.PortableRegions: true })
        {
            // A phone can accept the CPU rate. It may earn no accelerator premium.
            // Device-specific permission and a numerical check are separate from this quote.
            return processor == Processor.Cpu && Work.PortableProfile == WorkerEngineProfileDto.PortableRegionProfile &&
                Work.FitsPortableRegion() && (Profile == null || Profile == KernelProfileDto.ManagedRegion);
        }
        if (hardware is not { DeviceKind: ClientDeviceKind.Desktop,
                Engines: { OnnxInference: true, OnnxTraining: true, PortableRegions: false } engines })
            return false;
        if (processor == Processor.Cpu) return true;
        if (!Work.Float32Only || !Work.Arithmetic.Fits(Work.Operations) || Profile?.CpuOnly == true ||
            !hardware.AutomaticOnnx || engines.AcceleratorsAllowed != true ||
            engines.TrainingTimings is not { Valid: true } timings) return false;
        return processor switch
        {
            Processor.Gpu => engines.GpuVerified && hardware.GpuEstimatedTops > 0 &&
                hardware.ExecutionProvider == "gpu" && timings.Covers(Work.Phase!, "gpu", Work.Arithmetic),
            Processor.Npu => hardware.NpuVerified && hardware.NpuEstimatedTops > 0 &&
                hardware.ExecutionProvider is "gpu" or "npu" && timings.Covers(Work.Phase!, "npu", Work.Arithmetic),
            _ => false
        };
    }

    internal string Freeze(FrozenPrice price)
    {
        // Keep the accepted, per-task price readable by FrozenPrice.Restore. Store only fixed-size
        // estimates beside it, never copy paths, digests, tensor lists or reuse authorizations.
        var node = JsonSerializer.SerializeToNode(price)!;
        node[nameof(RegionDemand)] = JsonSerializer.SerializeToNode(this);
        return node.ToJsonString();
    }

    internal static RegionDemand? Read(string pricing)
    {
        using var document = JsonDocument.Parse(pricing);
        return document.RootElement.TryGetProperty(nameof(RegionDemand), out var demand)
            ? demand.Deserialize<RegionDemand>() : null;
    }
}
