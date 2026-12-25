namespace InfiniteGPU.Compute.Models;

public sealed partial record TriplaneConfiguration
{
    public int MeshSide(int requested)
    {
        int side = requested == 0 ? Field.Resolution : requested;
        if (side < 2 || (long)side * side > Array.MaxLength / 8)
            throw new InvalidDataException("The selected mesh resolution cannot be represented as two field slices.");
        return side;
    }

    public long TransferBytes(int block)
    {
        if ((uint)block >= (uint)Blocks) throw new ArgumentOutOfRangeException(nameof(block));
        checked
        {
            if (block == Blocks - 1) return 0;
            const int header = 13;
            if (block == Upsample)
                return header + 24 + 3L * Planes.OutputSide * Planes.OutputSide * Planes.Channels * sizeof(float);
            long image = 20 + (long)Image.Tokens * Image.Width * sizeof(float);
            if (block < Projection) return header + image;
            long rows = 40 + (long)Planes.Tokens * (Planes.Width + (long)Planes.Inner) * sizeof(float);
            return header + rows + (block == Upsample - 1 ? 0 : image);
        }
    }

    public long[] Workspace(int prefillChunkTokens, long maxImagePixels, long binaryBytes, long deferredImageBytes = 0,
        int meshResolution = 0)
    {
        if (prefillChunkTokens < 1 || maxImagePixels < 0 || binaryBytes < 0 || deferredImageBytes < 0)
            throw new ArgumentOutOfRangeException();
        var bytes = new long[Blocks];
        checked
        {
            long context = (long)Image.Tokens * Image.Width * sizeof(float);
            long source = binaryBytes + maxImagePixels * 4 + 36L * ImageSize;
            bytes[0] = 16L * ImageSize * ImageSize + Math.Max(source - deferredImageBytes, 7 * context);
            long imageTile = Math.Min(Image.Tokens, prefillChunkTokens);
            long scores = 2L * imageTile * Image.Tokens * Image.Heads * sizeof(float);
            long feed = 2L * imageTile * Image.Expansion * sizeof(float);
            Array.Fill(bytes, 10 * context + Math.Max(scores, feed), 1, Image.Layers);

            long residual = (long)Planes.Tokens * Planes.Width * sizeof(float);
            long hidden = (long)Planes.Tokens * Planes.Inner * sizeof(float);
            bytes[Projection] = context + 3 * residual + hidden;
            long tile = Math.Min(Planes.Tokens, prefillChunkTokens);
            long keys = Math.Max(Planes.Tokens, Image.Tokens);
            scores = 2L * tile * keys * Planes.Heads * sizeof(float);
            feed = 4L * tile * Planes.Expansion * sizeof(float);
            long attention = 8 * hidden + 2L * keys * Planes.Inner * sizeof(float) + scores;
            Array.Fill(bytes, context + residual + Math.Max(attention, 5 * hidden + feed),
                Projection + 1, Planes.Layers);
            long planes = 3L * Planes.OutputSide * Planes.OutputSide * Planes.Channels * sizeof(float);
            bytes[Upsample] = hidden + 4 * residual + 3 * planes;

            // Only two density slices and forward edge indices survive a slab. The MLP
            // and the coloured vertex stream operate on tiles, independent of face count.
            long side = MeshSide(meshResolution);
            int rows = FieldTile(prefillChunkTokens, (int)side);
            long fields = 4L * rows * (4L * Field.Features + 4L * Field.Hidden + 32);
            long cache = CacheProjection((int)side, rows, Field) ? side * side * Field.Hidden * sizeof(float) : 0;
            bytes[^1] = 2 * planes + 2 * side * side * (sizeof(float) + 8 * sizeof(int)) + fields + cache;
        }
        return bytes;
    }

    // Retain XY only while the cache fits within the byte cost of one expanded affine tile.
    public static bool CacheProjection(int side, int rows, RadianceField field) =>
        checked((long)side * side * field.Hidden) <= checked(rows * (field.Features + 2L * field.Hidden));

    public static int FieldTile(int prefillChunkTokens, int side)
    {
        if (prefillChunkTokens < 1 || side < 2) throw new ArgumentOutOfRangeException();
        // Three pairs of coordinates are exposed as one Span<byte> for the colour pass.
        int maxRows = int.MaxValue / (6 * sizeof(float)) / side;
        return checked(Math.Min(Math.Min(side, prefillChunkTokens), maxRows) * side);
    }
}
