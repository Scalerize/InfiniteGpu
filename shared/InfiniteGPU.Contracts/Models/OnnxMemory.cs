namespace InfiniteGPU.Contracts.Models;

/// <summary>Same graph and process accounting for the planner, the SQL reservation and the Windows job.</summary>
public static class OnnxMemory
{
    private const long MiB = 1L << 20;
    private const long Bucket = 64 * MiB;
    private const long MaximumScratch = 1536 * MiB;

    // CPU runtime, managed loader and optional accelerator driver. Buckets allow adjacent graphs
    // with slightly different sizes to reuse an isolated process under the same commitment limit.
    public const long AcceleratorOverhead = 384 * MiB;
    private static long Baseline(bool accelerated) => 384 * MiB + (accelerated ? AcceleratorOverhead : 0);

    // Compilation from disk keeps the inputs, the current weight data and its
    // serialization alive. Allow another stage for the iterator's preceding result.
    public static long CompilerWireLimit(long ramBytes, long inputBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(inputBytes);
        if (ramBytes <= Baseline(false)) return 0;
        return Math.Clamp((ramBytes - Baseline(false)) / 3 - inputBytes, 0, Array.MaxLength);
    }

    public static long Committed(long graphBytes, bool accelerated)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(graphBytes);
        long total = checked(graphBytes + Baseline(accelerated) + Math.Min(graphBytes / 2, MaximumScratch));
        return checked((total + Bucket - 1) / Bucket * Bucket);
    }

    /// <summary>Largest graph whose entire working set fits in the offered RAM.</summary>
    public static long GraphCapacity(long ramBytes, bool accelerated)
    {
        if (ramBytes <= 0) return 0;
        long room = ramBytes / Bucket * Bucket - Baseline(accelerated);
        if (room <= 0) return 0;
        // Exact integer inverse of g + min(floor(g/2), maximumScratch), including odd values.
        return Math.Max(room - (room + 1) / 3, room - MaximumScratch);
    }
}
