namespace InfiniteGPU.Contracts.Models;

/// <summary>Limits common to the ONNX planner, the stage catalog and executor bindings.</summary>
public static class StagePorts
{
    public const int MaximumCount = 1024;
    public const int MaximumMiB = 2047;
    public const int MaximumBytes = MaximumMiB << 20;

    public static int Bytes(int mib) => mib is >= 1 and <= MaximumMiB
        ? mib << 20 : throw new ArgumentOutOfRangeException(nameof(mib));
}
