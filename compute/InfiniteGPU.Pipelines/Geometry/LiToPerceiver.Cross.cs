using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Geometry;

internal sealed partial class LiToPerceiver
{
    internal void Cross(Tensor query, Tensor context, int index, bool local, bool groupHeads = true)
    {
        using var scope = NewDisposeScope();
        int heads = local ? config.PointHeads : config.VoxelHeads;
        int width = local ? config.PointWidth : config.VoxelAttention;
        int tile = local ? Tiles.Point : Tiles.Voxel;
        int count = checked((int)query.size(0));
        string root = Block(index, local);
        string attention = root + "ca_layer.";
        // The layout conversion may temporarily retain two K/V pairs. It fits in
        // the existing score buffer exactly when tile >= channels per head.
        int batch = groupHeads && tile >= width / heads ? HeadMajorAttention.BatchHeads(heads, count, tile) : 0;
        int group = batch == 0 ? 1 : Math.Min(heads / batch, 2 * Tiles.Dense / tile);
        int step = (int)Math.Min(count, (long)tile * group);
        var (key, value) = ContextKeys(context, root, local, heads, group > 1);
        using var buffer = group == 1 ? null : empty([1, step, width], query.dtype, device: query.device);
        for (int first = 0; first < count;)
        {
            cancellation.ThrowIfCancellationRequested();
            using var region = NewDisposeScope();
            int size = Math.Min(step, count - first);
            var input = query.narrow(0, first, size);
            Tensor attended;
            if (buffer is null)
                attended = Neural.Attention(Project(input), key, value, heads);
            else
            {
                // Projection and MLP tiles retain their original sizes and row order.
                attended = buffer.narrow(1, 0, size);
                for (int i = 0; i < size; i += tile)
                {
                    using var projection = NewDisposeScope();
                    int rows = Math.Min(tile, size - i);
                    attended.narrow(1, i, rows).copy_(Project(input.narrow(0, i, rows)));
                }
                HeadMajorAttention.Apply(attended, key, value, size, tile, batch, cancellation);
            }
            for (int i = 0; i < size; i += tile)
            {
                using var output = NewDisposeScope();
                int rows = Math.Min(tile, size - i);
                var residual = input.narrow(0, i, rows);
                residual.add_(weights.Linear(attended.narrow(1, i, rows).squeeze(0), attention + "linear_out"));
                residual.add_(FeedForward(weights.Norm(residual, root + "ca_ln", 1e-6), root + "ca_mlp", local));
            }
            first += size;
        }

        Tensor Project(Tensor rows)
        {
            using var batchScope = NewDisposeScope();
            var q = weights.Linear(weights.Norm(rows, attention + "layernorm_q", 1e-5), attention + "linear_q");
            return Rms(q, attention + "rmsnorm_q.scale").unsqueeze(0).MoveToOuterDisposeScope();
        }
    }

    private (Tensor Key, Tensor Value) ContextKeys(Tensor context, string root, bool local, int heads, bool reorder)
    {
        using var scope = NewDisposeScope();
        var pair = ProjectContext(context, root, local).chunk(2, -1);
        var key = Rms(pair[0], root + "ca_layer.rmsnorm_k.scale").unsqueeze(0);
        var value = pair[1].unsqueeze(0);
        if (reorder)
        {
            key = HeadMajorAttention.Split(key, heads).contiguous();
            value = HeadMajorAttention.Split(value, heads).contiguous();
        }
        return (key.MoveToOuterDisposeScope(), value.MoveToOuterDisposeScope());
    }
}
