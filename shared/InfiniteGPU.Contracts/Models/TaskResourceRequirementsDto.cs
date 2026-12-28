using System.Text.Json.Serialization;

namespace InfiniteGPU.Contracts.Models;

/// <summary>Resource minima common to automatic requests and individual worker assignments.</summary>
public abstract class ResourceBudget
{
    public long RamBytes { get; init; }
    public long DiskBytes { get; init; }
    public double MinimumComputeTops { get; init; }
    public double MinimumNetworkMbps { get; init; }
    public decimal SafetyFactor { get; init; } = 0.80m;
}

/// <summary>Input contract for tasks, studios and templates. Hardware selection belongs to the scheduler.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class TaskResourceRequirementsDto : ResourceBudget
{
    // Populated only by the server's artifact inspection, never by request fields.
    [JsonIgnore]
    public long WorkloadRamBytes { get; init; }
    [JsonIgnore]
    public long SourceBytes { get; init; }
    [JsonIgnore]
    public long InputBytes { get; init; }
    [JsonIgnore]
    public long TrainingProgramBytes { get; init; }
    // The estimator replaces any caller-supplied value with the immutable source metadata.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OnnxPackageDto? OnnxPackage { get; init; }
    // Operator and type constraints reconstructed from the inspected graph.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public KernelProfileDto? KernelProfile { get; init; }
}
