namespace InfiniteGPU.Contracts.Models;

/// <summary>Usable resources on a single worker, after reservations and safety margins. No device ID is shared.</summary>
public sealed record StageCapacityDto(long MemoryBytes, long DiskBytes)
{
    /// <summary>Paired capacity of the same PC after accounting for the SGD
    /// checkpoint and gradient barrier. Null for ordinary inference offers.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? OptimizerMemoryBytes { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? OptimizerDiskBytes { get; init; }

    public static long RequiredDisk(long modelBytes) => Math.Max(checked(modelBytes * 2), 64L << 20);
}
