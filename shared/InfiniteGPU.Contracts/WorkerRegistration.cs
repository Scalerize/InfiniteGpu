using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Contracts;

/// <summary>Single worker contract for public, personal and mobile offers.</summary>
public static class WorkerRegistration
{
    public static bool IsCurrent(HardwareCapabilitiesDto? offer) =>
        offer is { ProtocolVersion: HardwareCapabilitiesDto.ProfileProtocol,
            Engines: { Version: WorkerEngineProfileDto.Revision, AcceleratorsAllowed: not null, Limits: not null } }
        && AllowsTimings(offer, offer.Engines, offer.Engines.OnnxTimings)
        && (offer.Engines.ProjectionTimings is not { } native ||
            native.Valid && offer.DeviceKind == ClientDeviceKind.Desktop && offer.SupportsLanguage &&
            offer.Engines.AcceleratorsAllowed == true && offer.Engines.GpuVerified &&
            offer.ExecutionProvider == "gpu" && offer.CpuEstimatedTops > 0 && offer.GpuEstimatedTops > 0 &&
            offer.Engines.Limits.VideoMemoryBytes >= 64L << 20 &&
            (native.Backward == null || offer.Engines.LoraTraining))
        && (offer.Engines.TrainingTimings is not { } phases ||
            offer.LogicalRegionPhases && offer.Engines.OnnxTraining &&
            offer.Engines.PortableRegions == false && phases.Valid &&
            AllowsTimings(offer, offer.Engines, phases.Forward) &&
            AllowsTimings(offer, offer.Engines, phases.Backward))
        && (offer.DeviceKind, offer.OperatingSystem) is
            (ClientDeviceKind.Desktop, DeviceOperatingSystem.Windows) or
            (ClientDeviceKind.Phone, DeviceOperatingSystem.Android or DeviceOperatingSystem.Ios);

    private static bool AllowsTimings(HardwareCapabilitiesDto offer, WorkerEngineProfileDto engines,
        OnnxTimingsDto? timings) =>
        timings == null || offer.DeviceKind == ClientDeviceKind.Desktop && engines.OnnxInference &&
        offer.CpuEstimatedTops > 0 && timings.Valid &&
        (timings.Gpu.Length == 0 || offer.AutomaticOnnx && engines.AcceleratorsAllowed == true &&
            engines.GpuVerified && offer.GpuEstimatedTops > 0) &&
        (timings.Npu.Length == 0 || offer.AutomaticOnnx && engines.AcceleratorsAllowed == true &&
            offer.NpuVerified && offer.NpuEstimatedTops > 0);

    public static Task RegisterWorkerAsync(this ITaskHub hub, HardwareCapabilitiesDto offer)
    {
        ArgumentNullException.ThrowIfNull(hub);
        ArgumentNullException.ThrowIfNull(offer);
        if (!IsCurrent(offer))
            throw new ArgumentException("Unsupported or incomplete worker registration.", nameof(offer));

        return hub.JoinProfiledTasks(offer);
    }
}
