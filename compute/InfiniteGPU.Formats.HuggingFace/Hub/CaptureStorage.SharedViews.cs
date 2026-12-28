using System.Collections.Immutable;
using System.Security.Cryptography;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

public sealed partial class CaptureStorage
{
    // Only the sender builds this evidence. The two indices refer to entries in its
    // dense directory, not to names or metadata supplied in a model's JSON files.
    public sealed record SharedViews(string HeaderSha256, ImmutableArray<ImmutableArray<int>> Pairs);

    private readonly SharedViews? _sharedViews;

    public SharedViews? SharedViewsFor(SnapshotShard shard)
    {
        if (_sharedViews == null) return null;
        if (shard.Storage != this || shard.Bytes != LogicalBytes ||
            _physical.Values.Any(w => w.File != shard.Remote) ||
            _sharedViews.HeaderSha256 != HeaderDigest(shard.Header)) throw Invalid();
        return _sharedViews;
    }

    private static string HeaderDigest(byte[] header) => Convert.ToHexStringLower(SHA256.HashData(header));

    private static SharedViews? FindSharedViews(WeightSlice[] sorted, byte[] header)
    {
        Dictionary<WeightSlice, int>? first = null;
        List<ImmutableArray<int>>? pairs = null;
        for (int i = 0; i < sorted.Length; i++)
        {
            var view = sorted[i];
            // No transposition, packing, stripes or virtual address space. The
            // common case of disjoint contiguous tensors needs no second index.
            if (view.SourceLayout != null || view.Ggml != null || view.PackingModule != null ||
                (i == 0 || sorted[i - 1].Offset != view.Offset) &&
                (i + 1 == sorted.Length || sorted[i + 1].Offset != view.Offset)) continue;
            first ??= new(new DenseViewComparer());
            if (!first.TryAdd(view, i)) (pairs ??= []).Add([first[view], i]);
        }
        return pairs == null ? null : new(HeaderDigest(header), [.. pairs]);
    }

    private sealed class DenseViewComparer : IEqualityComparer<WeightSlice>
    {
        public bool Equals(WeightSlice? x, WeightSlice? y) =>
            x != null && y != null && x.File == y.File && x.Offset == y.Offset && x.Length == y.Length &&
            x.DType == y.DType && x.Dimensions.AsSpan().SequenceEqual(y.Dimensions);

        public int GetHashCode(WeightSlice view)
        {
            var key = new HashCode();
            key.Add(view.File);
            key.Add(view.Offset);
            key.Add(view.Length);
            key.Add(view.DType);
            foreach (long axis in view.Dimensions) key.Add(axis);
            return key.ToHashCode();
        }
    }
}
