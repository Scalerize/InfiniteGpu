using InfiniteGPU.Compute.Hub;

namespace InfiniteGPU.Backend.Features.Dispatch.Domain;

internal static class WorkerEngines
{
    // HardwareCapabilitiesJson is serialized by WorkerRegistry from a validated, typed DTO,
    // including on refresh. Its extension keys are fixed in WorkerEngineProfileDto. Embedded
    // strings cannot supply a marker because their quotes are escaped. Test the exact wire form.
    internal const string Phone = "\"deviceKind\":\"phone\"";
    internal const string Onnx = "\"onnxInference\":true";
    internal const string Automatic = "\"automaticOnnx\":true";
    // The primary ComputeTops column belongs to the GPU on a dual device. The
    // validated, finite FP32 NPU rate is a JSON number serialized by the server.
    // System.Text.Json writes positive values with a non-zero first digit or 0.
    // followed by fractional digits. Zero, null and omitted rates must all fail.
    internal const string NpuRate = "%\"npuEstimatedTops\":[1-9]%";
    internal const string FractionalNpuRate = "\"npuEstimatedTops\":0.";
    internal const string LogicalPhases = "\"logicalRegionPhases\":true";
    internal const string TrainingTimings = "\"trainingTimings\":{";
    internal const string PhaseMarker = "\"regionPhase\":";
    internal const string Portable = "\"portableRegions\":true";
    internal const string DirectRegions = "\"directRegions\":true";
    internal const string PortableMarker = "\"portableProfile\":\"" + WorkerEngineProfileDto.PortableRegionProfile + "\"";
    internal const string Training = "\"onnxTraining\":true";
    internal const string Lora = "\"loraTraining\":true";
    internal const string Unified = "\"unifiedMemory\":true";

    internal static bool Valid(HardwareCapabilitiesDto input)
    {
        if (!WorkerRegistration.IsCurrent(input) || input.Engines is not { Limits: { } limits } profile) return false;
        bool portable = profile.PortableRegions;
        if (input.LogicalRegionPhases && !portable && (!profile.OnnxInference || !profile.OnnxTraining) ||
            input.DirectRegions && !portable ||
            input.AutomaticOnnx && (input.ExecutionProvider is not ("gpu" or "npu") ||
                profile.AcceleratorsAllowed != true || input.CpuEstimatedTops is not > 0) ||
            !(profile.OnnxInference || portable || input.SupportsLanguage || input.SupportsPipelines) ||
            portable && !ValidPortable(input, profile) ||
            // A mobile runtime needs its own tested operator set. It cannot inherit the
            // Windows desktop kernel contract just by sending its version constants.
            input.DeviceKind == ClientDeviceKind.Phone && (profile.OnnxInference || profile.GpuVerified && !profile.UnifiedMemory) ||
            (profile.OnnxInference ? input.KernelRuntime != KernelRuntimeDto.Current : input.KernelRuntime != null) ||
            profile.OnnxTraining && !profile.OnnxInference ||
            profile.LoraTraining && !input.SupportsLanguage ||
            input.SupportsPipelines && input.PipelineRuntime != PipelineBundle.Runtime ||
            input.DirectActivations && !input.SupportsPipelines ||
            input.DirectLanguage == true && !input.SupportsLanguage ||
            input.TotalDiskBytes <= 0 || input.AvailableDiskBytes < 0 || input.AvailableDiskBytes > input.TotalDiskBytes ||
            input.SupportsPipelines && input.LanguageMemoryBytes <= 0 ||
            profile.AcceleratorsAllowed == false && (profile.GpuVerified || input.NpuVerified) ||
            limits.RamBytes <= 0 || limits.RamBytes > input.TotalRamBytes ||
            limits.VideoMemoryBytes < 0 || limits.VideoMemoryBytes > input.TotalVideoMemoryBytes ||
            limits.DiskBytes <= 0 || limits.DiskBytes > input.TotalDiskBytes ||
            limits.NetworkMbps is double rate && (!double.IsFinite(rate) || rate is <= 0 or > 100000))
            return false;

        // Measurements are for the owner. A name, a memory sample or a TOPS estimate alone
        // cannot activate an accelerator. A verified quantized NPU may have no FP32 estimate.
        if (input.NpuVerified && string.IsNullOrWhiteSpace(input.NpuName) ||
            profile.GpuVerified && (string.IsNullOrWhiteSpace(input.GpuName) ||
                input.TotalVideoMemoryBytes <= 0 || input.AvailableVideoMemoryBytes < 0 ||
                input.AvailableVideoMemoryBytes > input.TotalVideoMemoryBytes) ||
            !profile.GpuVerified && (input.TotalVideoMemoryBytes != 0 || input.AvailableVideoMemoryBytes != 0) ||
            profile.UnifiedMemory && input.TotalVideoMemoryBytes > input.TotalRamBytes)
            return false;

        return input.ExecutionProvider switch
        {
            "gpu" => (profile.OnnxInference || portable) && profile.AcceleratorsAllowed == true && profile.GpuVerified,
            "npu" => (profile.OnnxInference || portable) && profile.AcceleratorsAllowed == true && input.NpuVerified,
            "cpu" => true,
            _ => false
        };
    }

    // A portable worker can run typed, bounded regions, including a qualified logical
    // phase. It does not host full ONNX jobs or any model's optimizer.
    private static bool ValidPortable(HardwareCapabilitiesDto input, WorkerEngineProfileDto profile)
    {
        if (input.DeviceKind != ClientDeviceKind.Phone || profile.OnnxInference || !profile.UnifiedMemory ||
            profile.OnnxTraining || profile.LoraTraining || input.SupportsLanguage || input.SupportsPipelines ||
            input.MaxConcurrentTasks != 1)
            return false;
        if (!input.AutomaticOnnx)
            return input.ExecutionProvider == "cpu" && !profile.GpuVerified && !input.NpuVerified;
        if (input.Measurements is not { MetricsVersion: 2, CalibratedAt: not null, CpuGflops: > 0 } evidence ||
            profile.Limits is not { RamBytes: >= WorkerEngineProfileDto.PortableTensorBytes } limits)
            return false;
        if (profile.GpuVerified && (input.GpuEstimatedTops is not > 0 || evidence.GpuGflops is not > 0 ||
            evidence.GpuName != input.GpuName || input.ExecutionProvider != "gpu" ||
            limits.VideoMemoryBytes > limits.RamBytes || limits.VideoMemoryBytes < WorkerEngineProfileDto.PortableTensorBytes))
            return false;
        return !input.NpuVerified || input.NpuEstimatedTops > 0 && evidence.NpuVerified == true &&
            evidence.NpuGflops > 0 && evidence.NpuName == input.NpuName;
    }

    internal static HardwareCapabilitiesDto ApplyLimits(HardwareCapabilitiesDto input)
    {
        var limits = input.Engines?.Limits ?? throw new ArgumentException("Missing worker limits.", nameof(input));
        double? Cap(double? rate) => rate.HasValue && limits.NetworkMbps.HasValue
            ? Math.Min(rate.Value, limits.NetworkMbps.Value) : rate;
        return input with
        {
            AvailableRamBytes = Math.Min(input.AvailableRamBytes, limits.RamBytes),
            AvailableVideoMemoryBytes = Math.Min(input.AvailableVideoMemoryBytes, limits.VideoMemoryBytes),
            AvailableDiskBytes = Math.Min(input.AvailableDiskBytes, limits.DiskBytes),
            NetworkDownloadMbps = Cap(input.NetworkDownloadMbps),
            NetworkUploadMbps = Cap(input.NetworkUploadMbps)
        };
    }
}
