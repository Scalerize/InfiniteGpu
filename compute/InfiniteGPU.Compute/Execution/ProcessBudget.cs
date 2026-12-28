namespace InfiniteGPU.Compute.Execution;

/// <summary>Reserve room for driver staging within a worker's process memory allowance.</summary>
public static class ProcessBudget
{
    public const int ProjectionProbeMiB = 32;
    private const long DriverMargin = 24L << 20;
    private const long ProjectionBytesPerMiB = 2L << 20;

    // LanguageNodeClient offers half the remaining adapter allowance in complete MiB.
    public static long ProjectionMiB(long freeBytes) => Math.Max(0, freeBytes) / ProjectionBytesPerMiB;

    /// <summary>Maximum stage peak that leaves room for the native probe. Both free
    /// capacities already include the safety factor applied by the desktop lease.</summary>
    public static long ProjectionStageLimit(long processLimit, long safeRam, long safeVideo, bool unified)
    {
        const long staging = ProjectionProbeMiB * ProjectionBytesPerMiB;
        if (safeRam <= 0 || processLimit <= DriverMargin + staging ||
            ProjectionMiB(safeVideo) < ProjectionProbeMiB) return 0;
        long host = unified ? Math.Max(0, safeRam - staging) : safeRam;
        return Math.Min(host, processLimit - DriverMargin - staging);
    }

    /// <summary>
    /// A discrete adapter can still need host staging. On unified memory the driver may
    /// charge both the uploaded copy and an equally large transfer to the Windows Job.
    /// The original CPU tensor stays live so that each operation can fall back locally.
    /// </summary>
    public static long ProjectionBytes(long processLimit, long stageBytes, long adapterLimit)
    {
        if (stageBytes < 0 || processLimit <= stageBytes || adapterLimit <= 0) return 0;
        long afterDriver = processLimit - stageBytes - DriverMargin;
        return afterDriver <= 0 ? 0 : Math.Min(adapterLimit, afterDriver / 2);
    }
}
