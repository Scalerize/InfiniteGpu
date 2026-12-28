using System.Collections.Generic;

namespace InfiniteGPU.Runtime.OnnxRuntime.Admission;

public sealed record OnnxInferenceResult(IReadOnlyList<OnnxInferenceOutput> Outputs)
{
    /// <summary>Local execution evidence. Never serialize driver details as user output.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<RegionAttempt> Attempts { get; init; } = [];

    /// <summary>Usage class. Only a verified, strict accelerator placement can claim its rate.</summary>
    public string Device { get; init; } = "cpu";
    public double ComputeSeconds { get; init; }
    public long WorkingBytes { get; init; }
    public long AcceleratorBytes { get; init; }
}

public sealed record OnnxInferenceOutput(string Name, string ElementType, int[]? Dimensions, object? Data);
