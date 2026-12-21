using System.Collections.Generic;

namespace InfiniteGPU.Desktop.Services;

public sealed record OnnxInferenceResult(IReadOnlyList<OnnxInferenceOutput> Outputs)
{
    public string Device { get; init; } = "cpu";
}

public sealed record OnnxInferenceOutput(string Name, string ElementType, int[]? Dimensions, object? Data);
