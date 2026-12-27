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
    [System.Text.Json.Serialization.JsonIgnore]
    public long TrainingProgramBytes { get; init; }
    // The estimator replaces any caller-supplied value with the immutable source metadata.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public OnnxPackageDto? OnnxPackage { get; init; }
    // An optional caller restriction. An immutable captured package always supplies its own minimum.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public KernelProfileDto? KernelProfile { get; init; }
    public long RamBytes { get; init; }
    public long VideoMemoryBytes { get; init; }
    public long DiskBytes { get; init; }
    public double MinimumComputeTops { get; init; }
    public double MinimumNetworkMbps { get; init; }
    public bool RequiresGpu { get; init; }
    public bool RequiresNpu { get; init; }
    public decimal SafetyFactor { get; init; } = 0.80m;

    public bool ReservesAccelerator() => KernelProfileDto.ReservesAccelerator(RequiresGpu, RequiresNpu, VideoMemoryBytes);

    public bool CanPlaceInference(KernelProfileDto? profile) =>
        VideoMemoryBytes >= 0 && !(RequiresNpu && (RequiresGpu || VideoMemoryBytes > 0)) &&
        (profile == null || profile.IsValid() && profile.AllowsPlacement(RequiresGpu, RequiresNpu, VideoMemoryBytes));

    // Accelerator assignments require a desktop that validates the source against
    // its reservation. Leave ordinary CPU requests eligible for previous desktops.
    public KernelProfileDto? InferenceProfile(KernelProfileDto? fallback = null) =>
        KernelProfile ?? fallback ?? (ReservesAccelerator() ? KernelRuntimeDto.Current.Profile : null);
}
