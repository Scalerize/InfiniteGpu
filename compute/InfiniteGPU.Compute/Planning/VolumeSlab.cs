namespace InfiniteGPU.Compute.Planning;

/// <summary>A rectangular group of adjacent output scanlines. Retain the temporal and
/// spatial halo of the corresponding physical input, never a zero-filled interior seam.</summary>
public readonly record struct VolumeSlab(int Frames, int Rows)
{
    public static VolumeSlab Select(int frames, int height, int tile)
    {
        if (frames < 1 || height < 1 || tile < 1) throw new ArgumentOutOfRangeException(nameof(tile));
        return new(Math.Min(frames, Math.Max(1, tile / height)), Math.Min(height, tile));
    }

    // A single conditioning frame has no temporal overlap. If its complete convolution
    // and attention scratch are each smaller than one conversion buffer, row splitting
    // costs more than it saves and changes the reduction order before every solver step.
    public static int ConditioningTile(int height, int width, int channels, long latentArea, int tile)
    {
        if (height < 1 || width < 1 || channels < 1 || latentArea < 1 || tile < 1)
            throw new ArgumentOutOfRangeException(nameof(tile));
        const int elements = PipelinePlanner.ConversionBufferBytes / sizeof(float);
        if (latentArea > elements / 2 / latentArea) return tile;
        return new VolumeSlab(1, height).Scratch(width, channels, 3, 3, 3) <= elements
            ? Math.Max(tile, Math.Max(height, (int)latentArea)) : tile;
    }

    internal long Scratch(long width, int channels, int kernelFrames, int kernelHeight, int kernelWidth)
    {
        checked
        {
            long rows = (long)Frames * Rows;
            long halo = ((long)Frames + kernelFrames - 1) * (Rows + (long)kernelHeight - 1);
            // Bound the convolution's im2col fallback, the physical halo, normalization and
            // activation, a contiguous padded copy and the emitted slab.
            return width * channels * (rows * kernelFrames * kernelHeight * kernelWidth + 4 * halo + rows);
        }
    }
}
