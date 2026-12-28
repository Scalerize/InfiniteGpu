namespace InfiniteGPU.Contracts.Models;


public sealed class ExecutionMetricsDto
{
    public double ComputeSeconds { get; init; }
    public long WorkingBytes { get; init; }
    public long AcceleratorBytes { get; init; }
    public bool SharedMemory { get; init; }
    public int InputUnits { get; init; }
    public int OutputUnits { get; init; }
    public double DurationSeconds { get; init; }
    public string? Device { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? RegionPhase { get; init; }
    public double MemoryGBytes { get; init; }
}

public sealed class SubmitResultDto
{
    public Guid? LeaseId { get; init; }
    public Guid SubtaskId { get; init; }
    public DateTimeOffset CompletedAtUtc { get; init; }
    public ExecutionMetricsDto Metrics { get; init; } = new();
    public object? Outputs { get; init; }
}
