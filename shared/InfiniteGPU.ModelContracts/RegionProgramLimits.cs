namespace InfiniteGPU.Contracts.Models;

/// <summary>Limits of a single portable region, checked by both ends of a lease.</summary>
public static class RegionProgramLimits
{
    public const int GraphBytes = 64 << 10;
    public const int Ports = 128;
    public const int Rank = 8;
    public const int Steps = 128;
    public const long TensorBytes = 32L << 20;
    // Two scalar operations per multiply-add. Includes one 400 × 400 square product.
    public const long Operations = 128_000_000;

    public static bool Fits(long operations, long bytes, int steps) =>
        operations is > 0 and <= Operations &&
        bytes is > 0 and <= TensorBytes &&
        steps is > 0 and <= Steps;
}
