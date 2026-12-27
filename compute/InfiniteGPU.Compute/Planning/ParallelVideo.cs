using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Planning;

/// <summary>A joint video/text transformer with one output projection per fine time interval.
/// A single evaluation integrates all projections assigned to the current sampling step.</summary>
public sealed record ParallelVideo(DecoderConfig Language, int HeadWidth, int PatchHeight, int PatchWidth,
    int Refiners, int RefinementWidth, int ContextExpansion, int Steps)
{
    public const int SkipLayers = 2;
    public const int MaximumPrefix = 128;
    public const int MaximumPrompt = 1536;
    public const int TileFrames = 4;
    public const int TileRows = 4;
    public const int TileColumns = 8;
    public const int TileLength = TileFrames * TileRows * TileColumns;

    internal long RoutingElements(RenderExtent size, DiffusionLayout layout)
    {
        static long Groups(int length, int group) => (length - 1L) / group + 1;
        checked
        {
            long tiles = Groups((size.Frames - 1) / layout.TemporalScale + 1, TileFrames)
                * Groups(size.Height / layout.SpatialScale / PatchHeight, TileRows)
                * Groups(size.Width / layout.SpatialScale / PatchWidth, TileColumns);
            // Router scores are produced for one head at a time. Each pooled query tile
            // sees 16 windows per key tile. Keep padding and sparse gathers in the estimate.
            if (tiles * tiles > int.MaxValue) throw new ArgumentException("The selected video grid is too large.");
            return 8L * tiles * tiles + 1024L * tiles + 9L * TileLength * tiles * HeadWidth;
        }
    }
}
