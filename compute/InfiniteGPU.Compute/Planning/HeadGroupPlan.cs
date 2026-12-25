namespace InfiniteGPU.Compute.Planning;

/// <summary>Partition equal-width heads when Q/K/V dominate an attention layer.
/// The residual, normalized input and reassembled context remain at full width.</summary>
public readonly record struct HeadGroupPlan(int Count, int QueryRows, long Elements)
{
    public static HeadGroupPlan Select(int tokens, int width, int heads, int tile)
    {
        if (tokens < 1 || width < 1 || heads < 1 || width % heads != 0 || tile < 1)
            throw new InvalidDataException("Invalid attention group dimensions.");
        if (tile >= tokens || tile > heads / 2) return default;
        checked
        {
            long state = (long)tokens * width;
            int columns = tile * (width / heads);
            int rows = (int)Math.Min(Math.Min(tokens, heads), 2L * (width / heads));
            // Only a group of projections and contiguous K/V copies coexist.
            long projected = 5L * columns * tokens;
            long attention = rows * (2L * tile * tokens + 4L * columns);
            return new(tile, rows, 3 * state + projected + attention);
        }
    }

    // On very small grids, the feed-forward tile can be more expensive than
    // the saved Q/K/V. Preserve the dense path and its existing memory bound.
    public static HeadGroupPlan ForImage(int tokens, int width, int heads, int expansion, int tile)
    {
        var plan = Select(tokens, width, heads, tile);
        return plan.Count == 0 || tokens <= DenseImageLimit(width, expansion, tile) ? default : plan;
    }

    internal static long DenseImageLimit(int width, int expansion, int tile) =>
        checked(Math.Max(tile, (tile * (4L * width + 11L * expansion) - 1) / (7L * width)));

    // The output projection has no expanded hidden state. Only the residual and
    // merged context survive between tiles. Allow a quantized input copy, the
    // destination and one partial linear result, even on the streamed path.
    public int OutputRows(int tokens, int width)
    {
        if (Count < 1 || tokens < 1 || width < 1)
            throw new InvalidDataException("Invalid output projection dimensions.");
        long available = checked(Elements - 2L * tokens * width);
        if (available < 3L * width)
            throw new InvalidDataException("Insufficient projection workspace.");
        return (int)Math.Min(tokens, available / (3L * width));
    }

    public int DenseRows(int tokens, int width, int expansion, int tile, int expansionCopies = 8)
    {
        if (tokens < 1 || width < 1 || expansion < 1 || tile < 1 || expansionCopies < 1)
            throw new InvalidDataException("Invalid feed-forward dimensions.");
        if (Count == 0) return tile;
        checked
        {
            // Reuse the released score and projection space to avoid rereading streamed
            // feed-forward matrices once per query row on the smallest devices.
            long scratch = Elements - 2L * tokens * width;
            return (int)Math.Min(tokens, Math.Max(tile, scratch / ((long)expansionCopies * expansion + 4L * width)));
        }
    }

    internal long LayerElements(int tokens, int width, int expansion, int tile, int expansionCopies)
    {
        if (Count == 0) throw new InvalidOperationException("No split selected.");
        int rows = DenseRows(tokens, width, expansion, tile, expansionCopies);
        return Math.Max(Elements, checked(2L * tokens * width + rows * ((long)expansionCopies * expansion + 4L * width)));
    }
}
