using System.Runtime.InteropServices;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

/// <summary>Relative patch displacements plus the three interactions involving CLS. The
/// checkpoint can supply a shared table, a table per layer, or both. Query tiling bounds
/// the temporary mask even when the image contains many patches.</summary>
internal static class RelativeImageAttention
{
    internal static Tensor Apply(StageContext stage, VisionConfiguration config, Tensor q, Tensor k, Tensor v,
        string encoder, string attention)
    {
        const string suffix = "relative_position_bias.";
        string shared = encoder + suffix, local = attention + suffix;
        var weights = stage.Weights;
        int heads = stage.Section?.Count ?? config.NumAttentionHeads;
        var global = weights.Optional(shared + "relative_position_bias_table");
        var perLayer = weights.Optional(local + "relative_position_bias_table");
        using var scope = NewDisposeScope();
        int side = config.ImageSize / config.PatchSize;
        int count = checked(1 + side * side);
        long channels = (long)heads * config.HiddenSize / config.NumAttentionHeads;
        if (!q.shape.AsSpan().SequenceEqual([1L, count, channels]))
            throw new InvalidDataException("Mismatched relative patch grid.");
        var sharedIndex = weights.Optional(shared + "relative_position_index");
        var localIndex = weights.Optional(local + "relative_position_index");
        int tile = Math.Min(stage.Limits.PrefillChunkTokens, count);
        Tensor? output = tile < count ? empty_like(q) : null;
        for (int first = 0; first < count; first += tile)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var batch = NewDisposeScope();
            int rows = Math.Min(tile, count - first);
            Tensor? offsets = null;
            Tensor? mask = null;
            if (global is not null || perLayer is not null)
            {
                var bias = perLayer is null ? Gather(global!, sharedIndex) : Gather(perLayer, localIndex);
                if (perLayer is not null && global is not null) bias.add_(Gather(global, sharedIndex));
                mask = bias.view(1, rows, count, heads).permute(0, 3, 1, 2).contiguous();
            }
            var attended = Neural.Attention(q.narrow(1, first, rows), k, v, heads, mask);
            if (rows == count) output = attended.MoveToOuterDisposeScope();
            else output!.narrow(1, first, rows).copy_(attended);

            Tensor Gather(Tensor table, Tensor? known)
            {
                var index = known is not null ? known.reshape(count, count).narrow(0, first, rows).to_type(ScalarType.Int64) :
                    offsets ??= Indices(side, first, rows);
                return table.index_select(0, index.flatten());
            }
        }
        return output!.MoveToOuterDisposeScope();
    }

    private static Tensor Indices(int side, int first, int rows)
    {
        int count = checked(1 + side * side);
        long stride = 2L * side - 1;
        long special = stride * stride;
        var offsets = empty([rows, count], ScalarType.Int64);
        var positions = MemoryMarshal.Cast<byte, long>(offsets.bytes);
        for (int i = 0; i < rows; ++i)
        {
            var row = positions.Slice(i * count, count);
            int query = first + i - 1;
            if (query < 0)
            {
                row.Fill(special);
                row[0] = special + 2;
                continue;
            }
            row[0] = special + 1;
            long origin = (query / side + side - 1) * stride + query % side + side - 1;
            int index = 1;
            for (int y = 0; y < side; ++y)
            for (int x = 0; x < side; ++x)
                row[index++] = origin - y * stride - x;
        }
        return offsets;
    }
}
