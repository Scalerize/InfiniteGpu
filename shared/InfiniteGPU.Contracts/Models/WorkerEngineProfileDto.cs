using System.Text.Json.Serialization;

namespace InfiniteGPU.Contracts.Models;

/// <summary>
/// Versioned extensions to the worker offer. SupportsLanguage remains the decoder inference
/// flag and SupportsPipelines still requires an exact PipelineRuntime. No engine implies another.
/// ONNX inference includes the graph compiler and requires the complete graph contract.
/// </summary>
public sealed record WorkerEngineProfileDto(int Version)
{
    public const int Revision = 2;
    public const string PortableRegionProfile = "region-ir-v3";
    public const long PortableTensorBytes = RegionProgramLimits.TensorBytes;
    public const long PortableOperations = RegionProgramLimits.Operations;
    public const int PortableSteps = RegionProgramLimits.Steps;
    public const long PortableAcceleratorBytes = 64L << 20;
    // Three synthetic frames, the real frame, two compiled programs and their staging copies.
    public const int PortableProbeCopies = 8;
    public const long PortableProbeTensorBytes = PortableAcceleratorBytes / PortableProbeCopies;

    // Restricted to revalidated, canonical region graphs. Never implies general ONNX inference.
    [JsonPropertyName("portableRegions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool PortableRegions { get; init; }

    [JsonPropertyName("onnxInference")]
    public bool OnnxInference { get; init; }

    [JsonPropertyName("onnxTraining")]
    public bool OnnxTraining { get; init; }

    [JsonPropertyName("loraTraining")]
    public bool LoraTraining { get; init; }

    public bool GpuVerified { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OnnxTimingsDto? OnnxTimings { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TrainingRegionTimingsDto? TrainingTimings { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProjectionTimingsDto? ProjectionTimings { get; init; }

    // In a profiled offer only explicit consent permits accelerator execution.
    // Device measurements can still describe hardware that is not offered.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? AcceleratorsAllowed { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkerResourceLimitsDto? Limits { get; init; }

    // On these devices a distinct allocation of video memory also consumes the system RAM budget.
    [JsonPropertyName("unifiedMemory")]
    public bool UnifiedMemory { get; init; }
}

/// <summary>Owner ceilings, applied on initial registration and every subsequent capacity report.</summary>
public sealed record WorkerResourceLimitsDto(long RamBytes, long VideoMemoryBytes, long DiskBytes, double? NetworkMbps);

/// <summary>Verified targets and execution limits derived from the running engine. A lease is still required.</summary>
public readonly record struct WorkerAccelerators(bool Gpu, bool Npu, bool Optional, long MaxTensorBytes)
{
    public static WorkerAccelerators For(HardwareCapabilitiesDto offer)
    {
        if (offer.Engines is not { AcceleratorsAllowed: true } engine) return default;
        if (!engine.PortableRegions)
            return engine.OnnxInference ? new(engine.GpuVerified, offer.NpuVerified, false, long.MaxValue) : default;

        const long budget = WorkerEngineProfileDto.PortableAcceleratorBytes;
        if (!offer.AutomaticOnnx || !engine.UnifiedMemory || engine.Limits is not { RamBytes: >= budget } limits ||
            offer.AvailableRamBytes < budget) return default;
        bool gpu = engine.GpuVerified && limits.VideoMemoryBytes == budget && offer.AvailableVideoMemoryBytes >= budget;
        return new(gpu, offer.NpuVerified, true, WorkerEngineProfileDto.PortableProbeTensorBytes);
    }
}
