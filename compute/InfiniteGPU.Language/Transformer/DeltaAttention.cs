using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Numerics;
using static TorchSharp.torch;
using F = TorchSharp.torch.nn.functional;

namespace InfiniteGPU.Language.Transformer;

/// <summary>A causal depthwise convolution and a recurrent gated delta update. The two states
/// belong to the sequence and survive prompt chunk boundaries on the worker owning this layer.</summary>
internal sealed class DeltaAttention(IGatedWeights weights, string prefix, DeltaGeometry geometry, double epsilon,
    FrozenMatrix.GradientStep? gradient = null, int segment = 0)
{
    internal Tensor Transform(Tensor input, LayerCache? cache, CancellationToken ct, bool wide = false)
    {
        using var scope = NewDisposeScope();
        int count = checked((int)input.size(0));
        int heads = geometry.ValueHeads;
        int channels = geometry.Channels;
        var (qkv, z) = Project(input, "in_proj_qkv", "in_proj_z", "in_proj_qkvz", geometry.ConvWidth, geometry.JointProjection, false, ct);
        var (beta, alpha) = Project(input, "in_proj_b", "in_proj_a", "in_proj_ba", heads, geometry.JointRates, true, ct);
        var rates = F.softplus(alpha.to_type(ScalarType.Float32) + weights[prefix + "dt_bias"])
            .mul_(weights[prefix + (geometry.RawParameters ? "A_log" : "decay")]).exp_();
        beta = beta.to_type(ScalarType.Float32).sigmoid();
        var saved = cache?.Recurrent(qkv, geometry);
        var kernel = weights[prefix + "conv1d.weight"].view(geometry.ConvWidth, geometry.Kernel);
        var values = CausalConvolution.Activate(qkv, kernel, null, saved?.History, ct).to_type(ScalarType.Float32);
        var queries = Heads(values, 0, count, 1 / Math.Sqrt(channels));
        var keys = Heads(values, geometry.KeyWidth, count);
        var v = values.narrow(1, 2 * geometry.KeyWidth, geometry.ValueWidth).view(count, heads, channels);
        Tensor hidden;
        if (saved is { } sequence)
            hidden = DeltaVector.Supports(queries, sequence.State)
                ? DeltaVector.Update(queries, keys, v, rates, beta, sequence.State, get_num_threads(), ct)
                : Update(queries, keys, v, rates, beta, sequence.State, ct);
        else
            hidden = DeltaGradient.Update(queries, keys, v, rates, beta, segment,
                gradient ?? throw new InvalidOperationException("No training frame for this recurrent layer."));
        var normalized = DecoderBlock.Normalize(hidden, weights[prefix + "norm.weight"], epsilon);
        var gate = z.to_type(ScalarType.Float32);
        var output = normalized.view(count, geometry.ValueWidth)
            .mul_(geometry.SigmoidGate ? gate.sigmoid() : F.silu(gate)).to_type(input.dtype);
        var result = wide ? weights.PartialSum(output, prefix + "out_proj", ct)
            : weights.Project(output, prefix + "out_proj", ct);
        return result.MoveToOuterDisposeScope();
    }

    private (Tensor, Tensor) Project(Tensor x, string left, string right, string both, int width, bool joint,
        bool rates, CancellationToken ct)
    {
        if (!joint) return weights.Pair(x, prefix + left, prefix + right, ct);
        using var scope = NewDisposeScope();
        var result = weights.Project(x, prefix + both, ct);
        if (!geometry.GroupedProjections)
            return (result.narrow(1, 0, width).MoveToOuterDisposeScope(),
                result.narrow(1, width, result.size(1) - width).MoveToOuterDisposeScope());
        long tokens = result.size(0);
        int group = geometry.ValueHeads / geometry.KeyHeads;
        var packed = result.view(tokens, geometry.KeyHeads, -1);
        Tensor Part(int start, int count) => packed.narrow(2, start, count).reshape(tokens, -1);
        if (rates)
            return (Part(0, group).MoveToOuterDisposeScope(), Part(group, group).MoveToOuterDisposeScope());
        int key = geometry.Channels, value = group * key;
        var qkv = cat([Part(0, key), Part(key, key), Part(2 * key, value)], 1);
        return (qkv.MoveToOuterDisposeScope(), Part(2 * key + value, value).MoveToOuterDisposeScope());
    }

    private Tensor Heads(Tensor x, int start, int count, double scale = 1)
    {
        using var scope = NewDisposeScope();
        var block = x.narrow(1, start, geometry.KeyWidth).view(count, geometry.KeyHeads, geometry.Channels);
        var heads = block * block.square().sum(-1, keepdim: true).add_(epsilon).rsqrt_();
        // A single key head can expand to a stride-zero view. Apply scaling while each
        // logical element still has distinct storage.
        if (scale != 1) heads.mul_(scale);
        // Raw grouped value heads are consecutive. GGUF stores them in tiled order.
        if (geometry.ValueHeads != geometry.KeyHeads)
        {
            int repeat = geometry.ValueHeads / geometry.KeyHeads;
            heads = geometry.RawParameters || geometry.GroupedProjections
                ? heads.unsqueeze(2).expand(-1, -1, repeat, -1).reshape(count, geometry.ValueHeads, geometry.Channels)
                : heads.repeat(1, repeat, 1);
        }
        return heads.MoveToOuterDisposeScope();
    }

    internal static Tensor Update(Tensor q, Tensor k, Tensor v, Tensor decay, Tensor beta, Tensor state, CancellationToken ct,
        Tensor? checkpoints = null, int segment = 0)
    {
        using var scope = NewDisposeScope();
        var result = empty_like(v);
        for (long row = 0; row < q.size(0); row++)
        {
            ct.ThrowIfCancellationRequested();
            using var step = NewDisposeScope();
            if (checkpoints is not null && row > 0 && row % segment == 0)
                checkpoints.select(0, row / segment - 1).copy_(state);
            Advance(k, v, decay, beta, row, state);
            result.select(0, row).copy_(q.select(0, row).unsqueeze(1).matmul(state).squeeze(1));
        }
        return result.MoveToOuterDisposeScope();
    }

    internal static void Advance(Tensor k, Tensor v, Tensor decay, Tensor beta, long row, Tensor state)
    {
        var key = k.select(0, row).unsqueeze(1);
        state.mul_(decay.select(0, row).view(-1, 1, 1));
        var delta = (v.select(0, row) - key.matmul(state).squeeze(1)).mul_(beta.select(0, row).unsqueeze(-1));
        state.addcmul_(key.transpose(1, 2), delta.unsqueeze(1), 1);
    }
}
