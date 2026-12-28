using System.Text.Json;
using InfiniteGPU.Backend.Features.Delegation.Domain;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Backend.Features.Dispatch.Domain;

/// <summary>Revalidate the authorized computation against the current registered provider,
/// independently of the phase and chip reported by the provider.</summary>
internal sealed record PhaseLease(string? Pricing, string? Hardware, bool Gpu, bool Npu, long Video)
{
    private readonly record struct Evidence(FrozenPrice Price, bool Portable, bool AutomaticGpu, bool AutomaticNpu);

    internal bool Eligible() => Read() != null;

    internal bool Allows(LeaseSnapshot job, string phase, ExecutionMetricsDto report, string? portableProfile)
    {
        if (job.Type != TaskType.Inference || job.Api || job.Cooperative || job.Pipeline || job.Intermediate ||
            job.StageId != null || job.GroupId != null || job.PendingActivationId != null ||
            !job.Metered || job.RegionExpiresAtUtc == null || job.RegionMaxOutputBytes is not > 0 ||
            job.ProtocolVersion != HardwareCapabilitiesDto.ProfileProtocol ||
            job.RequiresGpu != Gpu || job.RequiresNpu != Npu || job.ReservedVideoBytes != Video ||
            Read() is not { } proof || phase != proof.Price.RegionPhase ||
            portableProfile != (proof.Portable ? WorkerEngineProfileDto.PortableRegionProfile : null) ||
            job.AutomaticGpu && !proof.AutomaticGpu || job.AutomaticNpu && !proof.AutomaticNpu ||
            report.InputUnits != 0 || report.OutputUnits != 0 || !(report.ComputeSeconds > 0) ||
            report.ComputeSeconds > report.DurationSeconds || report.WorkingBytes <= 0 ||
            report.WorkingBytes > Math.Min(proof.Price.RamBytes, Math.Min(job.Ram, job.ReservedRamBytes))) return false;

        if (proof.Portable)
        {
            // Optional mobile execution shares the RAM budget. No exclusive GPU or NPU reservation.
            if (Gpu || Npu || Video != 0 || job.PinnedProcessor) return false;
            if (report.Device == "cpu") return !report.SharedMemory && report.AcceleratorBytes == 0;
            if (!report.SharedMemory || report.AcceleratorBytes is <= 0 or > RegionProgramLimits.TensorBytes ||
                report.AcceleratorBytes > report.WorkingBytes) return false;
            return report.Device switch
            {
                "gpu" => job.AutomaticGpu && report.AcceleratorBytes <= job.VideoBytes,
                "npu" => job.AutomaticNpu,
                _ => false
            };
        }

        // A shared-memory NPU is charged against RAM. GPU allocations, including UMA,
        // always own a video reservation. Never normalize a wrong counter into a paid one.
        return (Gpu, Npu, report.Device) switch
        {
            (false, false, "cpu") => !report.SharedMemory && report.AcceleratorBytes == 0,
            (true, false, "gpu") => !report.SharedMemory && report.AcceleratorBytes > 0 &&
                report.AcceleratorBytes <= Math.Min(Video, job.VideoBytes),
            (false, true, "npu") => report.SharedMemory && report.AcceleratorBytes > 0 &&
                report.AcceleratorBytes <= Math.Min(proof.Price.RamBytes, Math.Min(job.Ram, job.ReservedRamBytes)),
            _ => false
        };
    }

    private Evidence? Read()
    {
        if (Pricing == null || Hardware == null || Gpu && Npu) return null;
        try
        {
            var price = FrozenPrice.Restore(Pricing);
            var chip = Gpu ? Processor.Gpu : Npu ? Processor.Npu : Processor.Cpu;
            if (price.RegionPhase is not ("forward" or "backward") || price.Unit != "item" || price.Limit != 1 ||
                price.TrainingSource != null || price.TrainingPhases || price.VideoBytes != Video ||
                TrainingBilling.PricedDevice(price) != chip || RegionDemand.Read(Pricing) is not { } demand ||
                demand.Ram != price.RamBytes || demand.Work.Phase != price.RegionPhase ||
                JsonSerializer.Deserialize<HardwareCapabilitiesDto>(Hardware, JsonSerializerOptions.Web) is not { } worker ||
                !WorkerEngines.Valid(worker) || !demand.Qualified(worker, chip)) return null;
            bool portable = worker.Engines!.PortableRegions;
            bool automatic = portable && demand.Profile?.CpuOnly != true && worker.AutomaticOnnx &&
                worker.Engines.AcceleratorsAllowed == true;
            return new(price, portable, automatic && worker.Engines.GpuVerified, automatic && worker.NpuVerified);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            return null;
        }
    }
}
