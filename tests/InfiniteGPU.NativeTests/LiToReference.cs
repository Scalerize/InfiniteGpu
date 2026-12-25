using InfiniteGPU.Compute.Models;
using InfiniteGPU.Pipelines.Runtime;
using static InfiniteGPU.Compute.Models.LiToConfiguration;
using static TorchSharp.torch;
using F = TorchSharp.torch.nn.functional;

/// <summary>Independent dense reference for the tiny fixture. Builds complete attention maps,
/// masks the shifted groups explicitly and convolves whole volumes in channel-first layout.</summary>
internal sealed class LiToReference(ModelWeights weights, LiToConfiguration config)
{
    internal Tensor Decode(Tensor latent)
    {
        using var scope = NewDisposeScope();
        int dim = config.Resolution;
        var axis = (arange(dim, dtype: ScalarType.Float32) + .5f) * (2f / dim) - 1;
        var centres = cartesian_prod(axis, axis, axis);
        var position = Encode(centres, Voxel + "net.zyx_pos_encoder.freq_bands");
        var query = weights[Voxel + "net.init_query"].reshape(-1, config.VoxelWidth) +
            weights.Linear(position, Voxel + "net.init_query_linear");
        var tokens = latent.squeeze(0);
        var voxels = Process(query, weights.Linear(tokens, Voxel + "input_linear"), null);
        var volume = Final(voxels, Voxel + "final_layer").reshape(1, dim, dim, dim, -1).permute(0, 4, 1, 2, 3).contiguous();
        var coordinates = Occupancy(volume);
        var xyz = (coordinates.to_type(ScalarType.Float32) + .5f) * (2f / config.GridSize) - 1;
        var points = Head(weights.Linear(Encode(xyz, Point + "xyz_encoding.freq_bands"), Point + "point_linear"),
            Point + "point_mlp");
        var features = Process(points, tokens, xyz);
        var shape = Head(features, Point + "gs_output_shape_mlp").view(-1, 10);
        var colour = Head(features, Point + "gs_output_color_mlp").view(-1, config.ColourWidth);
        var offsets = (2 * shape.narrow(1, 0, 3).sigmoid() - 1) * config.RegionScale;
        var means = offsets + xyz.unsqueeze(1).expand(-1, config.Expansion, -1).reshape(-1, 3);
        var rotations = F.normalize(shape.narrow(1, 3, 4), dim: 1);
        var sizes = ((shape.narrow(1, 7, 3).sigmoid() * config.Scale).square() +
            config.MinimumScale * config.MinimumScale).sqrt().log();
        var rgb = colour.narrow(1, 1, 3 * config.Harmonics).view(-1, config.Harmonics, 3);
        var alpha = colour.narrow(1, 0, 1) + config.OpacityBias;
        var result = cat([means, zeros_like(means), rgb.select(1, 0),
            rgb.narrow(1, 1, config.Harmonics - 1).transpose(1, 2).flatten(1), alpha, sizes, rotations], dim: 1);
        return result.MoveToOuterDisposeScope();
    }

    private Tensor Occupancy(Tensor raw)
    {
        Tensor Conv(Tensor input, string name) =>
            F.conv3d(input, weights[name + ".weight"], weights[name + ".bias"], padding: [1, 1, 1]);
        Tensor Activate(Tensor x, string name) =>
            weights.Norm(x.permute(0, 2, 3, 4, 1).contiguous(), name, 1e-5).silu().permute(0, 4, 1, 2, 3).contiguous();
        var current = Conv(raw, Volume + "input_layer");
        for (int i = 0; i < config.VolumeBlocks; ++i)
        {
            string root = config.VolumePrefix(i);
            if (weights.Has(root + ".conv.weight"))
            {
                var y = Conv(current, root + ".conv");
                long n = y.size(-1);
                current = y.view(1, -1, 2, 2, 2, n, n, n).permute(0, 1, 5, 2, 6, 3, 7, 4)
                    .reshape(1, -1, 2 * n, 2 * n, 2 * n);
            }
            else
            {
                var y = Conv(Activate(current, root + ".norm1"), root + ".conv1");
                current += Conv(Activate(y, root + ".norm2"), root + ".conv2");
            }
        }
        var occupancy = Conv(Activate(current, Volume + "out_layer.0"), Volume + "out_layer.2");
        return occupancy.squeeze().permute(2, 1, 0).sigmoid().ge(.5f).nonzero();
    }

    private Tensor Encode(Tensor position, string name)
    {
        var phase = position.unsqueeze(-1) * weights[name];
        return cat([position, phase.sin().flatten(1), phase.cos().flatten(1)], dim: 1);
    }

    private Tensor Process(Tensor state, Tensor context, Tensor? points)
    {
        bool local = points is not null;
        int heads = local ? config.PointHeads : config.VoxelHeads;
        for (int block = 0; block < (local ? config.PointBlocks : config.VoxelBlocks); ++block)
        {
            var root = $"{(local ? PointStack : VoxelStack)}{block}.";
            var input = local ? weights.Linear(context, root + "kv_linear") : context;
            var ca = root + "ca_layer.";
            var query = weights.Linear(weights.Norm(state, ca + "layernorm_q", 1e-5), ca + "linear_q");
            var kv = weights.Linear(weights.Norm(input, ca + "layernorm_kv", 1e-5), ca + "linear_kv").chunk(2, 1);
            state += Attention(query, kv[0], kv[1], heads, ca, null);
            state += Mlp(weights.Norm(state, root + "ca_ln", 1e-6), root + "ca_mlp", local);
            for (int i = 0; i < (local ? config.PointSelfLayers : config.VoxelSelfLayers); ++i)
            {
                string layer = $"{root}sa_layers.{i}.";
                var rows = weights.Norm(state, $"{root}ln1_layers.{i}", 1e-6);
                var qkv = weights.Linear(rows, layer + "linear_qkv").chunk(3, 1);
                Tensor? mask = null;
                if (points is not null)
                {
                    var cells = (points / config.WindowSize + .5f * (i % 2)).floor();
                    mask = cells.unsqueeze(1).ne(cells.unsqueeze(0)).any(2);
                }
                state += Attention(qkv[0], qkv[1], qkv[2], heads, layer, mask);
                state += Mlp(weights.Norm(state, $"{root}ln2_layers.{i}", 1e-6), $"{root}mlp_layers.{i}", local);
            }
        }
        return state;
    }

    private Tensor Attention(Tensor q, Tensor k, Tensor v, int heads, string name, Tensor? mask)
    {
        long width = q.size(1) / heads;
        Tensor Heads(Tensor x) => x.reshape(-1, heads, width).transpose(0, 1);
        Tensor Norm(Tensor x, string role) =>
            x / (x.square().mean([1], keepdim: true) + 1e-8).sqrt() * weights[name + "rmsnorm_" + role + ".scale"];
        var scores = Heads(Norm(q, "q")).matmul(Heads(Norm(k, "k")).transpose(1, 2)) / Math.Sqrt(width);
        if (mask is not null) scores = scores.masked_fill(mask, double.NegativeInfinity);
        return weights.Linear(scores.softmax(2).matmul(Heads(v)).transpose(0, 1).flatten(1), name + "linear_out");
    }

    private Tensor Final(Tensor x, string name) =>
        weights.Linear(weights.Norm(x, name + ".norm_final", 1e-6), name + ".linear");

    private Tensor Head(Tensor rows, string name) =>
        Final(Mlp(weights.Norm(rows, name + ".0", 1e-6), name + ".1", true), name + ".2");

    private Tensor Mlp(Tensor x, string name, bool gated)
    {
        if (gated)
        {
            var halves = weights.Linear(x, name + ".w12").chunk(2, 1);
            return weights.Linear(halves[0].silu() * halves[1], name + ".w3");
        }
        var hidden = weights.Linear(x, name + ".fc1");
        return weights.Linear(Neural.Activate(hidden, "gelu_new"), name + ".fc2");
    }
}
