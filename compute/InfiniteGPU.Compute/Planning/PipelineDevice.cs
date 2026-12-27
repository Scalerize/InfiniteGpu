namespace InfiniteGPU.Compute.Planning;

/// <summary>Usable resources for one stage, after host limits, active reservations and safety margins.</summary>
public readonly record struct PipelineDevice(Guid Id, long MemoryBytes, long DiskBytes, double Bandwidth,
    double NetworkMbps, double LatencyMs, bool Cached)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool SupportsTensorSections { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool SupportsGuidance { get; init; }
    internal bool Fits(long memory, long disk) => memory <= MemoryBytes && disk <= DiskBytes;

    internal double ServiceTime(BlockStage stage) =>
        stage.MemoryBytes / (Math.Max(.1, Bandwidth) * 1e9) +
        (Cached ? 0 : stage.DownloadBytes / (Math.Max(.01, NetworkMbps) * 125000)) + LatencyMs / 1000;
}

public readonly record struct DeviceStage(BlockStage Stage, Guid? PreferredDevice, long MemoryLimit)
{
    /// <summary>FP32 matrix size at which this PC needs bounded row reads. Zero keeps all weights resident.</summary>
    public long StreamFromBytes { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool ExtendedStreaming { get; init; }
}
