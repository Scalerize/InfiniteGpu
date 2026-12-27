using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Compute.Execution;

/// <summary>Pack and restore only the occupied elements of one bounded tile. The same
/// row/stride logic is used for a local copy, a peer frame and its reverse derivative.</summary>
public static class TensorTiles
{
    public static void Pack(TensorRegion region, ReadOnlySpan<float> input, Span<float> tile, int position = 0)
    {
        Validate(region, input.Length, tile.Length, position);
        while (!tile.IsEmpty)
        {
            var (offset, length) = region.Run(position, tile.Length);
            input.Slice(offset, length).CopyTo(tile);
            tile = tile[length..];
            position += length;
        }
    }

    public static void Merge(TensorRegion region, Span<float> output, ReadOnlySpan<float> tile,
        Exchange operation, int position = 0)
    {
        Validate(region, output.Length, tile.Length, position);
        while (!tile.IsEmpty)
        {
            var (offset, length) = region.Run(position, tile.Length);
            TensorReduction.Merge(operation, output.Slice(offset, length), tile[..length]);
            tile = tile[length..];
            position += length;
        }
    }

    private static void Validate(TensorRegion region, int buffer, int tile, int position)
    {
        if (buffer != region.Storage || tile <= 0 || position < 0 || position > region.Elements - tile)
            throw new InvalidDataException("This tensor tile does not match the reserved interval.");
    }
}
