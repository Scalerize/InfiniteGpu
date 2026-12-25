namespace InfiniteGPU.Compute.Planning;

public readonly record struct HybridVisionBounds(int GroupRows, int Groups, long TotalRows)
{
    public HybridVisionBounds Include(HybridVisionBounds other) => new(
        Math.Max(GroupRows, other.GroupRows), Math.Max(Groups, other.Groups), Math.Max(TotalRows, other.TotalRows));

    public bool Contains(HybridVisionBounds other) => other.GroupRows <= GroupRows &&
        other.Groups <= Groups && other.TotalRows <= TotalRows;
}

public sealed partial record HybridVisionGeometry
{
    /// <summary>Relative indexes are patch embedding, each hybrid layer, then projection.
    /// No full video, full attention matrix or concatenated patch buffer is required.</summary>
    public long[] Workspace(HybridVisionBounds bounds, int maxImagePixels, int prefillChunkTokens, long binaryBytes)
    {
        if (bounds.GroupRows < 1 || maxImagePixels < 1 || prefillChunkTokens < 1 || binaryBytes < 0)
            throw new ArgumentOutOfRangeException();
        checked
        {
            var bytes = new long[Blocks];
            long n = bounds.GroupRows;
            long width = Encoder.Width;
            long rows = Math.Min(prefillChunkTokens, n);
            long pixels = n * PatchSize * PatchSize;
            long features = n * width;
            long patchTile = Math.Max(rows, (long)Merge * Merge) * (PatchWidth + 4L * width);
            bytes[0] = binaryBytes + 7L * maxImagePixels +
                (features + pixels * (Channels * (long)TemporalPatchSize + 6) + patchTile) * sizeof(float);
            long tile = Math.Min(rows, 2L * Encoder.HeadWidth);
            long attention = 10 * features + 2 * tile * n * Encoder.Heads;
            long convolution = (6L + (long)Encoder.Kernel * Encoder.Kernel) * features;
            long feedForward = 5 * features + 3L * rows * Encoder.Expansion;
            for (int i = 0; i < Encoder.Layers; ++i)
            {
                long op = Encoder.Operators[i] == 'c' ? convolution : attention;
                bytes[1 + i] = sizeof(float) * Math.Max(Math.Max(op, 16 * features), feedForward);
            }
            long projected = n / Merge / Merge;
            long scratch = Math.Min(projected, rows) * (MergedWidth + 8L * ProjectorHiddenSize + TextWidth);
            bytes[^1] = (features + projected * TextWidth + scratch) * sizeof(float);
            return bytes;
        }
    }

    public long TransferBytes(int block, HybridVisionBounds bounds)
    {
        if ((uint)block >= (uint)Blocks) throw new ArgumentOutOfRangeException(nameof(block));
        bool projected = block == Blocks - 1;
        return this.TransferBytes(bounds, projected ? TextWidth : Encoder.Width, projected);
    }
}
