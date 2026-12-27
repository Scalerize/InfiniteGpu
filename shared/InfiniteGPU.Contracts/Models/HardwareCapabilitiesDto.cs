namespace InfiniteGPU.Contracts.Models;

public sealed record AvailableCapacityDto(long RamBytes, long VideoBytes, long DiskBytes,
    double? DownloadMbps, double? UploadMbps, double? ApiLatencyMs)
{
    public DeviceMeasurementsDto? Measurements { get; init; }
}

public record HardwareCapabilitiesDto
{
    // Decoder leases from this revision can require compact weight ranges and streamed gradients.
    public const int NativeDecoderProtocol = 3;
    public const int TensorProtocol = 4;
    public const int TensorTrainingProtocol = 5;
    public const int ComponentProtocol = 5;
    public const int CaptureProtocol = 5;
    public const int KernelProtocol = 5;
    public const int ProfileProtocol = 6;

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public WorkerEngineProfileDto? Engines { get; init; }

    // Both fields are absent on older Windows clients.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ClientDeviceKind? DeviceKind { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DeviceOperatingSystem? OperatingSystem { get; init; }

    // Owner-facing hardware measurements are distinct from the limits offered to the scheduler.
    public DeviceMeasurementsDto? Measurements { get; init; }
    public int ProtocolVersion { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public KernelRuntimeDto? KernelRuntime { get; init; }
    public bool SupportsLanguage { get; init; }
    public long LanguageMemoryBytes { get; init; }
    public decimal MinimumGrossHourly { get; init; }
    public bool PersonalOnly { get; init; }
    public bool SupportsPipelines { get; init; }
    // Session opt-in. Older workers omit this field and use storage for every boundary.
    public bool DirectActivations { get; init; }
    // Per-session route hint. Both endpoints still negotiate and authorize the connection.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? DirectLanguage { get; init; }
    public string? PipelineRuntime { get; init; }
    public long LanguageCacheBytes { get; init; }
    public double? MemoryBandwidthGBps { get; init; }
    public double? CpuEstimatedTops { get; init; }
    public double? GpuEstimatedTops { get; init; }
    public double? NpuEstimatedTops { get; init; }
    public bool NpuVerified { get; init; }
    public int CpuCoreCount { get; init; }
    public long TotalRamBytes { get; init; }
    public long AvailableRamBytes { get; init; }
    public string? GpuName { get; init; }
    public string? GpuVendor { get; init; }
    public long TotalVideoMemoryBytes { get; init; }
    public long AvailableVideoMemoryBytes { get; init; }
    public string? NpuName { get; init; }
    public long TotalDiskBytes { get; init; }
    public long AvailableDiskBytes { get; init; }
    public double? NetworkDownloadMbps { get; init; }
    public double? NetworkUploadMbps { get; init; }
    public double? NetworkLatencyMs { get; init; }
    public string? ExecutionProvider { get; init; }
    public int MaxConcurrentTasks { get; init; } = 1;
    public int ActiveTaskCount { get; init; }
    public DateTime MeasuredAtUtc { get; init; } = DateTime.UtcNow;
}
