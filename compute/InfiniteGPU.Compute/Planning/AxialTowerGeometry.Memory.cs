namespace InfiniteGPU.Compute.Planning;

public sealed partial record AxialTowerGeometry
{
    // Keep at most one full K/V pair per image or window. A fallback SDPA path
    // can retain logits and probabilities for every query in the current tile.
    public long LayerWorkspace(int rows, int tile, bool local)
    {
        checked
        {
            long width = HiddenSize;
            long context = local ? Math.Min(rows, Patches) : rows;
            long queries = Math.Min(tile, context);
            // A non-contiguous window needs a local copy of its input, output,
            // K and V in addition to the three raster buffers. The rotation table
            // also has a window view which may require contiguous storage.
            long raster = local ? Math.Max(6L * rows, 3L * rows + 4L * context) : 6L * rows;
            long rotation = (rows + (local ? context : 0)) * (width / NumAttentionHeads);
            long vectors = (raster + 8L * queries) * width + rotation;
            long scores = 2L * queries * context * NumAttentionHeads;
            long ff = ResidualElements(rows) + Math.Min(rows, tile) * (2L * IntermediateSize + 3L * width);
            return sizeof(float) * Math.Max(vectors + scores, ff);
        }
    }

    // The attention buffers have gone out of scope before the MLP. Reuse its
    // capacity so a short query tile does not force repeated reads of the FFN.
    public int FeedForwardRows(int rows, int tile, bool local)
    {
        long room = LayerWorkspace(rows, tile, local) / sizeof(float) - ResidualElements(rows);
        return (int)Math.Clamp(room / (2L * IntermediateSize + 3L * HiddenSize), 1, rows);
    }

    private long ResidualElements(int rows) => checked((long)rows * (2L * HiddenSize + HiddenSize / NumAttentionHeads));

    public int OutputRows(int inputGridRows)
    {
        int patches = inputGridRows == 0 ? Patches : inputGridRows;
        if (patches < 1 || patches % MergeSize != 0 || patches / MergeSize % MergeSize != 0)
            throw new InvalidDataException("Invalid merge grid.");
        return patches / MergeSize / MergeSize;
    }
}
