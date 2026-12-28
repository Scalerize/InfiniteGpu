namespace InfiniteGPU.Contracts.Models;

/// <summary>Limits for a disk-backed compiler or a worker assembling a pinned stage.</summary>
public sealed record OnnxCompilationDto(long MaxStageModelBytes, int MaxStages,
    OnnxPackageDto? Package = null, long MaxTransferBytes = 0)
{
    /// <summary>Wire limit for one mean loss and all trainable gradients. Only set for a distributed SGD barrier.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxGradientContributionBytes { get; init; }

    // Supplied by the server only for an implicit, single-request compilation.
    // Missing limits preserve the exact batch count of every older contract.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxAutoMicroBatches { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxStageRuns { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool CanChooseBatches => MaxAutoMicroBatches is >= 2 and <= 1024 && MaxStageRuns is >= 2 and <= 4096;

    public static int BatchWindow(int batches, int roots)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batches);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(roots);
        return Math.Min(batches, Math.Clamp(32 / roots, 1, 8));
    }
}
