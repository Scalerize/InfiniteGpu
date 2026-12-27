namespace InfiniteGPU.Contracts.Models;

/// <summary>Last hardware sample for the device owner's dashboard, never a dispatch input.</summary>
public sealed record DeviceMeasurementsDto
{
    public int MetricsVersion { get; init; }
    public DateTimeOffset? Timestamp { get; init; }
    public DateTimeOffset? CalibratedAt { get; init; }
    public int? CpuCores { get; init; }
    public double? CpuFrequencyGhz { get; init; }
    public double? CpuGflops { get; init; }
    public string? GpuName { get; init; }
    public string? GpuVendor { get; init; }
    public double? GpuGflops { get; init; }
    public double? VideoMemoryAvailable { get; init; }
    public double? VideoMemoryBudgetGb { get; init; }
    public string? NpuName { get; init; }
    public string? NpuProvider { get; init; }
    // The dashboard obtains this flag from the registered execution profile, never a periodic sample.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool NpuVerified { get; init; }
    public double? NpuGflops { get; init; }
    public double? MemoryTotalGb { get; init; }
    public double? MemoryAvailableGb { get; init; }
    public double? NetworkDownlinkMbps { get; init; }
    public double? NetworkUplinkMbps { get; init; }
    public double? NetworkLatencyMs { get; init; }
    public double? StorageFreeGb { get; init; }
    public double? StorageTotalGb { get; init; }
}
