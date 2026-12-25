namespace InfiniteGPU.Language.Transformer;

/// <summary>Bucket exact short distances and progressively wider intervals up to the configured saturation distance.</summary>
internal static class DistanceBuckets
{
    internal static long[] Indices(int queries, int keys, int buckets, int maxDistance, bool bidirectional, int offset = 0)
    {
        var map = new long[checked(queries * keys)];
        int side = bidirectional ? buckets / 2 : buckets;
        int exact = side / 2;
        double scale = (side - exact) / Math.Log((double)maxDistance / exact);
        for (int row = 0; row < queries; row++)
        for (int col = 0; col < keys; col++)
        {
            int distance = offset + row - col;
            int n = bidirectional ? Math.Abs(distance) : Math.Max(0, distance);
            int bucket = n < exact ? n : Math.Min(side - 1, exact + (int)(Math.Log((double)n / exact) * scale));
            map[row * keys + col] = bucket + (bidirectional && distance < 0 ? side : 0);
        }
        return map;
    }
}
