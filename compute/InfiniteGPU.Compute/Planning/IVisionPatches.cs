namespace InfiniteGPU.Compute.Planning;

/// <summary>Shared spatial and temporal sampling for grid encoders. One grid can be split from adjacent frames.</summary>
public interface IVisionPatches
{
    int PatchSize { get; }
    int TemporalPatchSize { get; }
    int Channels { get; }
    int Merge { get; }
    int Factor { get; }
    int PatchWidth { get; }
    HybridVisionSampling Image { get; }
    HybridVisionSampling Video { get; }
}

public static class VisionPatchSampling
{
    /// <summary>One group is resident at a time. In the aggregate pixel limit, rounding to
    /// temporal patches can add no more than one group of padding.</summary>
    public static HybridVisionBounds MaxGrid(this IVisionPatches model, bool video, int maxImagePixels, int maxImageSide,
        int maxVideoFrames, int inputGridRows = 0)
    {
        if (maxImageSide < model.Factor || maxImagePixels < (long)model.Factor * model.Factor || video && maxVideoFrames < 1)
            throw new InvalidDataException("A visual patch group exceeds the available resolution.");
        checked
        {
            var sampling = video ? model.Video : model.Image;
            int temporal = video ? model.TemporalPatchSize : 1;
            int frames = video ? Math.Min(maxVideoFrames, sampling.MaxFrames) : 1;
            int groups = 1 + (frames - 1) / temporal;
            int side = maxImageSide / model.Factor * model.Factor;
            long total = sampling.MaxPixels;
            if (sampling.PadToGrid && total != long.MaxValue)
                total = total > long.MaxValue / temporal ? long.MaxValue : total * temporal;
            if (sampling.CapPixelsPerFrame)
                total = Math.Max(total, (long)(sampling.MinPixels * 1.05) * frames);
            long area = Math.Min(Math.Min(maxImagePixels, (long)side * side), total / temporal);
            int rows = (int)(area / ((long)model.Factor * model.Factor) * model.Merge * model.Merge);
            if (inputGridRows > 0) rows = Math.Min(inputGridRows, rows);
            if (rows < 1) throw new InvalidDataException("Insufficient processor pixel budget.");
            long bound = (long)rows * groups;
            if (total != long.MaxValue)
                bound = Math.Min(bound, total / temporal / model.PatchSize / model.PatchSize +
                    (video && !sampling.PadToGrid ? rows : 0));
            return new(rows, groups, bound);
        }
    }

    public static long TransferBytes(this IVisionPatches grid, HybridVisionBounds bounds, int width, bool projected)
    {
        long rows = projected ? bounds.TotalRows / grid.Merge / grid.Merge : bounds.TotalRows;
        // IGPA header, frame count, a rank-two FP32 matrix and a five-int source grid.
        return checked(9 + 52L * bounds.Groups + sizeof(float) * rows * width);
    }
}
