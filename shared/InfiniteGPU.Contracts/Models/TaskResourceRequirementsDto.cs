namespace InfiniteGPU.Contracts.Models;

/// <summary>
/// Conservative peak resources reserved for one subtask. A zero value means
/// that the resource is not constrained, never that the resource is unknown.
/// </summary>
public sealed class TaskResourceRequirementsDto
{
    // Populated only by the server's artifact inspection, never by request fields.
    [System.Text.Json.Serialization.JsonIgnore]
    public long WorkloadRamBytes { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public long InputBytes { get; init; }
    // The estimator replaces any caller-supplied value with the immutable source metadata.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public OnnxPackageDto? OnnxPackage { get; init; }
    public long RamBytes { get; init; }
    public long VideoMemoryBytes { get; init; }
    public long DiskBytes { get; init; }
    public double MinimumComputeTops { get; init; }
    public double MinimumNetworkMbps { get; init; }
    public bool RequiresGpu { get; init; }
    public bool RequiresNpu { get; init; }
    public decimal SafetyFactor { get; init; } = 0.80m;
}
