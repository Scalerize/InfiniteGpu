namespace InfiniteGPU.Contracts.Models;

/// <summary>Device and memory decisions made by the scheduler for one worker lease.</summary>
public sealed class AssignedResourcesDto : ResourceBudget
{
    public long VideoMemoryBytes { get; init; }
    public bool RequiresGpu { get; init; }
    public bool RequiresNpu { get; init; }

    public bool ReservesAccelerator() => KernelProfileDto.ReservesAccelerator(RequiresGpu, RequiresNpu, VideoMemoryBytes);

    public bool CanPlaceInference(KernelProfileDto? profile) =>
        VideoMemoryBytes >= 0 && !(RequiresNpu && (RequiresGpu || VideoMemoryBytes > 0)) &&
        (profile == null || profile.IsValid() && profile.AllowsPlacement(RequiresGpu, RequiresNpu, VideoMemoryBytes));
}
