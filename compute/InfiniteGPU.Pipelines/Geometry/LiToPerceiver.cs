using InfiniteGPU.Compute.Models;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;
using static InfiniteGPU.Compute.Models.LiToConfiguration;
using Approximate = TorchSharp.Modules.GELU.Approximate;

namespace InfiniteGPU.Pipelines.Geometry;

/// <summary>Both voxel and point towers use residual cross-attention and self-attention.
/// Only keys and values span the whole context. Projection and attention rows are tiled.</summary>
internal sealed partial class LiToPerceiver(ModelWeights weights, LiToConfiguration config, int prefillChunkTokens,
    CancellationToken cancellation, string points = Point, string voxel = Voxel)
{
    internal LiToTiles Tiles { get; } = config.Tiles(prefillChunkTokens);

    internal Tensor VoxelQueries()
    {
        using var scope = NewDisposeScope();
        var positions = LiToWindowPlan.Centres(config.Resolution, config.QueryCount);
        var query = weights[voxel + "net.init_query"].reshape(config.QueryCount, config.VoxelWidth).clone();
        var frequencies = weights[voxel + "net.zyx_pos_encoder.freq_bands"];
        for (int start = 0; start < config.QueryCount; start += Tiles.Dense)
        {
            cancellation.ThrowIfCancellationRequested();
            using var tile = NewDisposeScope();
            int rows = Math.Min(Tiles.Dense, config.QueryCount - start);
            var position = positions.narrow(0, start, rows);
            query.narrow(0, start, rows).add_(weights.Linear(Encode(position, frequencies), voxel + "net.init_query_linear"));
        }
        return query.MoveToOuterDisposeScope();
    }

    internal Tensor PointQueries(Tensor positions)
    {
        int count = checked((int)positions.size(0));
        var query = empty([count, config.PointWidth], ScalarType.Float32);
        var frequencies = weights[points + "xyz_encoding.freq_bands"];
        for (int start = 0; start < count; start += Tiles.Dense)
        {
            cancellation.ThrowIfCancellationRequested();
            using var tile = NewDisposeScope();
            int rows = Math.Min(Tiles.Dense, count - start);
            var position = positions.narrow(0, start, rows);
            var hidden = weights.Linear(Encode(position, frequencies), points + "point_linear");
            query.narrow(0, start, rows).copy_(Head(hidden, "point_mlp"));
        }
        return query;
    }

    private static Tensor Encode(Tensor position, Tensor frequencies)
    {
        var phases = (position.unsqueeze(-1) * frequencies).flatten(1);
        return cat([position, phases.sin(), phases.cos()], dim: 1);
    }

    internal Tensor Head(Tensor rows, string name)
    {
        using var scope = NewDisposeScope();
        name = points + name;
        var x = FeedForward(weights.Norm(rows, name + ".0", 1e-6), name + ".1", true);
        return weights.Linear(weights.Norm(x, name + ".2.norm_final", 1e-6), name + ".2.linear")
            .MoveToOuterDisposeScope();
    }

    internal void Update(Tensor query, Tensor context, int index, LiToWindowPlan[]? windows = null)
    {
        int layers = windows is null ? config.VoxelSelfLayers : config.PointSelfLayers;
        for (int i = 0; i < layers; ++i)
            Step(query, context, index, i, windows?[i % windows.Length]);
    }

    // Cross-attention is row independent and precedes only the first self-attention in a block.
    // At a shift boundary, every result depends on the complete next window.
    internal void Step(Tensor query, Tensor context, int index, int layer, LiToWindowPlan? window)
    {
        if (layer == 0) Cross(query, context, index, window is not null);
        Self(query, index, layer, window);
    }

    private string Block(int index, bool local) =>
        (local ? points + "perceiver.blocks." : voxel + "net.encoder.blocks.") + index + ".";

    internal void Self(Tensor query, int index, int layer, LiToWindowPlan? window)
    {
        bool local = window is not null;
        string root = Block(index, local);
        int heads = local ? config.PointHeads : config.VoxelHeads;
        int tile = local ? Tiles.Point : Tiles.Voxel;
        string attention = $"{root}sa_layers.{layer}.";
        string norm = $"{root}ln1_layers.{layer}";
        if (window is null) GlobalSelf(query, attention, norm, heads, tile);
        else WindowSelf(query, attention, norm, heads, window);

        string denseNorm = $"{root}ln2_layers.{layer}";
        string dense = $"{root}mlp_layers.{layer}";
        for (long first = 0; first < query.size(0); first += Tiles.Dense)
        {
            cancellation.ThrowIfCancellationRequested();
            using var scope = NewDisposeScope();
            var rows = query.narrow(0, first, Math.Min(Tiles.Dense, query.size(0) - first));
            rows.add_(FeedForward(weights.Norm(rows, denseNorm, 1e-6), dense, local));
        }
    }

    private Tensor ProjectContext(Tensor context, string root, bool local)
    {
        using var scope = NewDisposeScope();
        string attention = root + "ca_layer.";
        if (local) context = weights.Linear(context, root + "kv_linear");
        var normalized = weights.Norm(context, attention + "layernorm_kv", 1e-5);
        if (local) context.Dispose();
        return weights.Linear(normalized, attention + "linear_kv").MoveToOuterDisposeScope();
    }

    private void GlobalSelf(Tensor query, string attention, string norm, int heads, int tile)
    {
        using var scope = NewDisposeScope();
        var projections = Project(query, attention, norm);
        var key = projections[1].unsqueeze(0);
        var value = projections[2].unsqueeze(0);
        for (long first = 0; first < query.size(0); first += tile)
        {
            cancellation.ThrowIfCancellationRequested();
            using var batch = NewDisposeScope();
            long count = Math.Min(tile, query.size(0) - first);
            var q = projections[0].narrow(0, first, count).unsqueeze(0);
            var attended = Neural.Attention(q, key, value, heads);
            query.narrow(0, first, count).add_(weights.Linear(attended.squeeze(0), attention + "linear_out"));
        }
    }

    private void WindowSelf(Tensor query, string attention, string norm, int heads, LiToWindowPlan plan)
    {
        foreach (var batch in plan.Batches)
        {
            cancellation.ThrowIfCancellationRequested();
            using var scope = NewDisposeScope();
            var indices = plan.Order.narrow(0, batch.First, batch.Rows);
            var rows = query.index_select(0, indices);
            var packed = rows.view(batch.Windows, batch.Length, -1);
            var projected = Project(packed, attention, norm);
            int step = Math.Min(batch.Length, Tiles.Point / batch.Windows);
            for (int first = 0; first < batch.Length; first += step)
            {
                cancellation.ThrowIfCancellationRequested();
                using var tile = NewDisposeScope();
                int count = Math.Min(step, batch.Length - first);
                var q = projected[0].narrow(1, first, count);
                var attended = Neural.Attention(q, projected[1], projected[2], heads);
                packed.narrow(1, first, count).add_(weights.Linear(attended, attention + "linear_out"));
            }
            query.index_copy_(0, indices, rows);
        }
    }

    private Tensor[] Project(Tensor query, string attention, string norm)
    {
        using var scope = NewDisposeScope();
        var packed = weights.Linear(weights.Norm(query, norm, 1e-6), attention + "linear_qkv").chunk(3, -1);
        Rms(packed[0], attention + "rmsnorm_q.scale");
        Rms(packed[1], attention + "rmsnorm_k.scale");
        foreach (var value in packed) value.MoveToOuterDisposeScope();
        return packed;
    }

    private Tensor Rms(Tensor projected, string scale)
    {
        using var scope = NewDisposeScope();
        var inverse = projected.square().mean([-1], keepdim: true).add_(1e-8).rsqrt_();
        projected.mul_(inverse).mul_(weights[scale]);
        return projected;
    }

    private Tensor FeedForward(Tensor state, string name, bool gated)
    {
        if (!gated) return weights.Linear(weights.Linear(state, name + ".fc1").gelu(Approximate.tanh), name + ".fc2");
        var pair = weights.Linear(state, name + ".w12").chunk(2, -1);
        return weights.Linear(pair[0].silu().mul_(pair[1]), name + ".w3");
    }
}
