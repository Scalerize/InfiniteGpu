using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Text;

internal static class RelativePositions
{
    // One embedding per signed distance and head. Unfold is a view. Only the current
    // query rows are materialized by Rows, independent of the total sequence length.
    internal static Tensor Distances(ModelWeights weights, string key, int length, int buckets, int maxDistance,
        bool bidirectional)
    {
        using var scope = NewDisposeScope();
        var ids = Indices(1, checked(2 * length - 1), buckets, maxDistance, bidirectional, length - 1);
        var values = weights.Lookup(key, ids);
        return values.transpose(0, 1).contiguous().unfold(1, length, 1).MoveToOuterDisposeScope();
    }

    internal static Tensor Rows(Tensor distances, long first, long count)
    {
        using var scope = NewDisposeScope();
        return distances.narrow(1, distances.size(1) - first - count, count).flip(1)
            .unsqueeze(0).MoveToOuterDisposeScope();
    }

    internal static Tensor Buckets(int queries, int keys, int buckets, int maxDistance, bool bidirectional, int offset = 0) =>
        tensor(Indices(queries, keys, buckets, maxDistance, bidirectional, offset));

    internal static long[] Indices(int queries, int keys, int buckets, int maxDistance, bool bidirectional, int offset = 0) =>
        DistanceBuckets.Indices(queries, keys, buckets, maxDistance, bidirectional, offset);
}
