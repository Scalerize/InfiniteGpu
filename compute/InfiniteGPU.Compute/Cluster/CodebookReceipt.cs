namespace InfiniteGPU.Compute.Cluster;

/// <summary>One IGPA frame containing an int32 matrix with one row per non-terminal codebook prediction.</summary>
public sealed record CodebookReceipt(int Sequence, int Frames, long Bytes, string Sha256)
{
    public static string FileName(int sequence) => FormattableString.Invariant($"codes.{sequence}.activation");

    public static long Size(int frames, int codebooks)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frames);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(codebooks);
        return checked(29L + (long)frames * codebooks * sizeof(int));
    }
}
