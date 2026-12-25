using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Runtime;

/// <summary>Evaluate independent heads with contiguous keys and values. The effective
/// tile grows along the query axis while keeping the score matrix budget unchanged.</summary>
internal static class HeadMajorAttention
{
    // Keep an independent head per CPU thread, if this reduces the number of passes
    // over the keys and values. With a single query tile the ordinary path is cheaper.
    internal static int BatchHeads(int heads, long tokens, int rows)
    {
        int threads = get_num_threads();
        return tokens > rows && threads < heads ? threads : 0;
    }

    internal static Tensor Split(Tensor x, long heads) =>
        x.view(1, x.size(1), heads, x.size(2) / heads).transpose(1, 2);

    internal static void Apply(Tensor query, Tensor key, Tensor value, int length, int rows, int heads,
        CancellationToken cancellation)
    {
        using var scope = NewDisposeScope();
        int total = checked((int)key.size(1));
        if (heads < 1 || heads > total || rows < 1 || length < 1 || length > query.size(1))
            throw new InvalidDataException("Invalid attention tile.");
        var all = Split(query, total);
        // Holding heads × query rows constant preserves the memory bound even if
        // the CPU implementation materializes all scores. Each head sees every key.
        int step = (int)Math.Min(length, (long)total * rows / heads);
        for (int first = 0; first < total; first += heads)
        {
            using var group = NewDisposeScope();
            int count = Math.Min(total - first, heads);
            var keys = key.narrow(1, first, count);
            var values = value.narrow(1, first, count);
            var queries = all.narrow(1, first, count);
            for (int start = 0; start < length;)
            {
                cancellation.ThrowIfCancellationRequested();
                using var tile = NewDisposeScope();
                int size = Math.Min(length - start, step);
                var input = queries.narrow(2, start, size);
                // Queries are consumed exactly once. Their storage can hold the
                // concatenated attention result without allocating another sequence.
                var output = nn.functional.scaled_dot_product_attention(input, keys, values);
                input.copy_(output);
                start += size;
            }
        }
    }
}
