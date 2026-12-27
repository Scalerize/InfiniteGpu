using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

/// <summary>Residual and attention blocks shared by the image and spatio-temporal UNets and VAEs.</summary>
internal sealed partial class DiffusionBlocks(ModelWeights weights, int groups, double epsilon, int frames, CancellationToken ct,
    int maxRows = int.MaxValue)
{
    internal Tensor Conv(Tensor input, string name, int stride = 1, int? padding = null)
    {
        long pad = padding ?? weights.Describe(name + ".weight").Dimensions[^1] / 2;
        return weights.Convolve(input, name, [stride, stride], [pad, pad]);
    }

    private Tensor TemporalConv(Tensor input, string name)
    {
        long pad = weights.Describe(name + ".weight").Dimensions[2] / 2;
        return weights.Convolve(input, name, [1, 1, 1], [pad, 0, 0]);
    }

    internal Tensor Group(Tensor input, string key, double? eps = null) =>
        nn.functional.group_norm(input, groups, weights[key + ".weight"], weights[key + ".bias"], eps ?? epsilon);

    private Tensor Volume(Tensor x) =>
        x.reshape(-1, frames, x.size(1), x.size(2), x.size(3)).transpose(1, 2);

    private static Tensor Images(Tensor volume) => volume.transpose(1, 2).flatten(0, 1);

    internal Tensor TimeOutput(Tensor input, string name) => Images(TemporalConv(Volume(input), name));

    private Tensor Mix(Tensor spatial, Tensor temporal, string name, bool reverse)
    {
        var alpha = weights[name + ".time_mixer.mix_factor"].sigmoid();
        return reverse ? temporal * alpha + spatial * (1 - alpha) : spatial * alpha + temporal * (1 - alpha);
    }

    internal Tensor Residual(Tensor input, string root, Tensor? time = null)
    {
        ct.ThrowIfCancellationRequested();
        using var scope = NewDisposeScope();
        bool temporal = weights.Has(root + ".time_mixer.mix_factor");
        string spatial = temporal ? root + ".spatial_res_block" : root;
        var skip = weights.Has(spatial + ".conv_shortcut.weight") ? Conv(input, spatial + ".conv_shortcut") : input;
        var hidden = Conv(nn.functional.silu(Group(input, spatial + ".norm1")), spatial + ".conv1");
        if (time is not null)
        {
            var bias = weights.Linear(nn.functional.silu(time), spatial + ".time_emb_proj");
            hidden.add_(bias.unsqueeze(-1).unsqueeze(-1));
        }
        var result = skip + Conv(nn.functional.silu(Group(hidden, spatial + ".norm2")), spatial + ".conv2");
        if (!temporal) return result.MoveToOuterDisposeScope();

        string key = root + ".temporal_res_block";
        var sequence = Volume(result);
        var signal = TemporalConv(nn.functional.silu(Group(sequence, key + ".norm1")), key + ".conv1");
        if (time is not null)
        {
            var bias = weights.Linear(nn.functional.silu(time), key + ".time_emb_proj");
            signal.add_(bias.reshape(-1, frames, bias.size(-1), 1, 1).transpose(1, 2));
        }
        var processed = sequence + TemporalConv(nn.functional.silu(Group(signal, key + ".norm2")), key + ".conv2");
        return Images(Mix(sequence, processed, root, reverse: time is null)).MoveToOuterDisposeScope();
    }

    internal Tensor Bottleneck(Tensor input, string root)
    {
        using var scope = NewDisposeScope();
        var hidden = Residual(input, root + ".resnets.0");
        for (int i = 0; weights.Has($"{root}.attentions.{i}.group_norm.weight"); i++)
        {
            string key = $"{root}.attentions.{i}";
            var x = Group(hidden, key + ".group_norm").flatten(2).transpose(1, 2);
            var result = Attention(x, x, key, 1, TemporalUnetLayout.QueryRows(maxRows, x.size(0), 1, x.size(1)));
            hidden = hidden + result.transpose(1, 2).reshape(hidden.shape);
            string block = $"{root}.resnets.{i + 1}";
            if (weights.Has(block + ".norm1.weight") || weights.Has(block + ".spatial_res_block.norm1.weight"))
                hidden = Residual(hidden, block);
        }
        return hidden.MoveToOuterDisposeScope();
    }

    private Tensor Attention(Tensor x, Tensor context, string path, int heads, int tile = int.MaxValue)
    {
        using var scope = NewDisposeScope();
        bool old = weights.Has(path + ".query.weight");
        var (query, key, value) = weights.Branches(x, context, path + (old ? ".query" : ".to_q"),
            path + (old ? ".key" : ".to_k"), path + (old ? ".value" : ".to_v"));
        var mixed = Neural.AttentionRows(query, key, value, heads, tile, ct);
        return weights.Linear(mixed, path + (old ? ".proj_attn" : ".to_out.0")).MoveToOuterDisposeScope();
    }

    private Tensor Gated(Tensor input, string path)
    {
        using var scope = NewDisposeScope();
        var pair = weights.Linear(input, path + ".net.0.proj").chunk(2, -1);
        return weights.Linear(pair[0] * pair[1].gelu(), path + ".net.2").MoveToOuterDisposeScope();
    }

    internal Tensor Transformer(Tensor hidden, Tensor? context, string root, int heads, int tile = int.MaxValue,
        bool onlyCrossAttention = false)
    {
        using var scope = NewDisposeScope();
        if (weights.Has(root + ".norm_in.weight"))
            hidden = hidden + Gated(weights.Norm(hidden, root + ".norm_in", 1e-5), root + ".ff_in");
        using var norm = weights.Norm(hidden, root + ".norm1", 1e-5);
        var source = onlyCrossAttention ? context ?? throw new InvalidDataException("Missing attention context.") : norm;
        var x = Attention(norm, source, root + ".attn1", heads, tile);
        x.add_(hidden);
        using (var after = weights.Norm(x, root + ".norm2", 1e-5))
        using (var cross = Attention(after, context ?? after, root + ".attn2", heads, tile))
            x.add_(cross);
        for (long first = 0; first < x.size(1); first += tile)
        {
            ct.ThrowIfCancellationRequested();
            using var batch = NewDisposeScope();
            var rows = x.narrow(1, first, Math.Min(tile, x.size(1) - first));
            rows.add_(Gated(weights.Norm(rows, root + ".norm3", 1e-5), root + ".ff"));
        }
        return x.MoveToOuterDisposeScope();
    }

    internal static Tensor TimeFeatures(Tensor values, int channels, int shift = 0, bool flip = true)
    {
        using var scope = NewDisposeScope();
        int half = channels / 2;
        if (half <= shift) throw new InvalidDataException("Invalid time projection.");
        var frequency = (arange(half, dtype: ScalarType.Float32) * (-Math.Log(10000) / (half - shift))).exp();
        var phase = values.reshape(-1, 1) * frequency;
        var encoding = flip ? cat([phase.cos(), phase.sin()], -1) : cat([phase.sin(), phase.cos()], -1);
        if (channels % 2 != 0) encoding = nn.functional.pad(encoding, new long[] { 0, 1 });
        return encoding.MoveToOuterDisposeScope();
    }

    internal Tensor Embed(Tensor x, string root) => Embed(weights, x, root);

    internal static Tensor Embed(ModelWeights weights, Tensor x, string root) => weights.Linear(
        nn.functional.silu(weights.Linear(x, root + ".linear_1")), root + ".linear_2");

    internal Tensor Spatial(Tensor input, Tensor context, string root, int heads)
    {
        using var scope = NewDisposeScope();
        ct.ThrowIfCancellationRequested();
        if (!weights.Has(root + ".proj_in.weight")) return input;
        bool linear = weights.Describe(root + ".proj_in.weight").Dimensions.Length == 2;
        var x = Group(input, root + ".norm", 1e-6);
        long b = x.size(0) / frames, patches = x.size(2) * x.size(3);
        x = linear ? weights.Linear(x.flatten(2).transpose(1, 2), root + ".proj_in") :
            Conv(x, root + ".proj_in").flatten(2).transpose(1, 2);

        for (int n = 0; weights.Has($"{root}.transformer_blocks.{n}.norm1.weight"); n++)
        {
            int rows = TemporalUnetLayout.QueryRows(maxRows, x.size(0), heads, Math.Max(x.size(1), context.size(1)));
            x = Transformer(x, context, $"{root}.transformer_blocks.{n}", heads, rows);
            string temporal = $"{root}.temporal_transformer_blocks.{n}";
            if (!weights.Has(temporal + ".norm1.weight")) continue;
            var ids = arange(frames, dtype: ScalarType.Float32).repeat(b);
            var pos = Embed(TimeFeatures(ids, (int)x.size(-1)), root + ".time_pos_embed");
            var sequence = (x + pos.unsqueeze(1)).reshape(b, frames, patches, -1).transpose(1, 2).flatten(0, 1);
            var vectors = context.reshape(b, frames, context.size(1), -1).narrow(1, 0, 1)
                .expand(b, patches, -1, -1).flatten(0, 1);
            var mixed = Transformer(sequence, vectors, temporal, heads).reshape(b, patches, frames, -1)
                .transpose(1, 2).flatten(0, 1);
            x = Mix(x, mixed, root, false);
        }
        if (linear) x = weights.Linear(x, root + ".proj_out");
        x = x.transpose(1, 2).reshape(input.size(0), -1, input.size(2), input.size(3));
        if (!linear) x = Conv(x, root + ".proj_out");
        return (input + x).MoveToOuterDisposeScope();
    }

    internal Tensor Enlarge(Tensor x, string root, long[]? target = null)
    {
        using var scope = NewDisposeScope();
        var expanded = nn.functional.interpolate(x, target ?? [x.size(2) * 2, x.size(3) * 2]);
        return Conv(expanded, root + ".conv").MoveToOuterDisposeScope();
    }
}
