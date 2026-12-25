using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Runtime;

/// <summary>Maximum shape admitted for a tensor before allocating its storage.</summary>
internal readonly record struct ActivationLimit(ScalarType Type, int Rank, long Elements)
{
    internal static ActivationLimit Floats(int rank, long rows, long width) =>
        new(ScalarType.Float32, rank, checked(rows * width));

    internal static ActivationLimit Integers(int length = 0) =>
        new(ScalarType.Int32, length == 0 ? 0 : 1, length == 0 ? 1 : length);
}
