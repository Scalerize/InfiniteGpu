namespace InfiniteGPU.Backend.Features.Inference.Domain;

/// <summary>One graph and the largest independent example. Placement is separate from billing.</summary>
internal readonly record struct OnnxWorkingSet(long ModelRamBytes, long InputBytes)
{
    internal static OnnxWorkingSet Estimate(long graphBytes, long inputBytes) =>
        new(AddCopies(512L << 20, graphBytes, 2), inputBytes);

    // Both admission paths reserve the source, decoded tensor and execution buffer.
    // Keep saturation for the estimator even when a caller supplies extreme measurements.
    internal long PeakBytes => AddCopies(ModelRamBytes, InputBytes, 3);

    private static long AddCopies(long baseline, long bytes, int copies) =>
        bytes > (long.MaxValue - baseline) / copies ? long.MaxValue : baseline + copies * bytes;
}
