using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;
using Approximate = TorchSharp.Modules.GELU.Approximate;

namespace InfiniteGPU.Pipelines.Diffusion;

/// <summary>Fractional positions use the centre of each compressed interval. Frequencies
/// span the full hidden dimension and are split across heads only after padding.</summary>
internal readonly record struct LtxRotation(Tensor Cosine, Tensor Sine)
{
    internal static LtxRotation Create(Tensor positions, int channels, int heads)
    {
        using var scope = NewDisposeScope();
        int axes = checked((int)positions.size(-1));
        int count = channels / (2 * axes);
        if (count < 1 || channels % (2 * heads) != 0) throw new InvalidDataException("Invalid rotary grid.");
        var rates = tensor(Enumerable.Range(0, count)
            .Select(i => (float)(Math.Pow(10000, i / (double)Math.Max(1, count - 1)) * (Math.PI / 2))).ToArray());
        var angles = ((positions.unsqueeze(-1) * 2 - 1) * rates).transpose(-1, -2).flatten(1);
        int padding = channels / 2 - count * axes;
        if (padding != 0) angles = nn.functional.pad(angles, new long[] { padding, 0 });
        angles = angles.view(1, -1, heads, channels / (2 * heads));
        return new(angles.cos().MoveToOuterDisposeScope(), angles.sin().MoveToOuterDisposeScope());
    }

    internal void Apply(Tensor value)
    {
        using var scope = NewDisposeScope();
        var pair = value.view(value.size(0), value.size(1), Cosine.size(2), 2, -1).unbind(-2);
        var real = pair[0].mul(Cosine).sub_(pair[1] * Sine);
        pair[1].mul_(Cosine).add_(pair[0] * Sine);
        pair[0].copy_(real);
    }
}

/// <summary>Gated attention and feed-forward projections common to the text
/// connectors, visual stream, audio stream and cross-modality exchanges.</summary>
internal sealed class LtxAttention(ModelWeights weights, int tile, CancellationToken ct)
{
    internal static Tensor Rms(Tensor values, long axis = -1)
    {
        using var scope = NewDisposeScope();
        return (values * values.square().mean([axis], keepdim: true).add_(1e-6).rsqrt()).MoveToOuterDisposeScope();
    }

    internal Tensor Attend(Tensor query, Tensor context, string path, int heads,
        LtxRotation? rotation = null, LtxRotation? keys = null, bool perturb = false)
    {
        using var scope = NewDisposeScope();
        var values = weights.Linear(context, path + "to_v");
        Tensor result;
        if (perturb) result = values;
        else
        {
            var q = weights.Normalize(weights.Linear(query, path + "to_q"), path + "norm_q", true, 1e-6);
            var k = weights.Normalize(weights.Linear(context, path + "to_k"), path + "norm_k", true, 1e-6);
            rotation?.Apply(q);
            (keys ?? rotation)?.Apply(k);
            result = q.size(1) == k.size(1)
                ? VideoAttention.Apply(q, k, values, heads, tile, ct)
                : Neural.AttentionRows(q, k, values, heads, Math.Min(tile, checked(2 * (int)q.size(-1) / heads)), ct);
        }
        var gate = weights.Linear(query, path + "to_gate_logits").sigmoid().mul_(2).unsqueeze(-1);
        result.view(result.size(0), result.size(1), heads, -1).mul_(gate);
        return weights.Linear(result, path + "to_out.0").MoveToOuterDisposeScope();
    }

    internal void Feed(Tensor hidden, string path, Tensor[]? modulation = null)
    {
        for (long first = 0; first < hidden.size(1); first += tile)
        {
            ct.ThrowIfCancellationRequested();
            using var batch = NewDisposeScope();
            long count = Math.Min(tile, hidden.size(1) - first);
            var rows = hidden.narrow(1, first, count);
            var input = Rms(rows);
            Tensor Param(int index)
            {
                var value = modulation![index];
                return value.size(1) == 1 ? value : value.narrow(1, first, count);
            }
            if (modulation != null) input.mul_(1 + Param(4)).add_(Param(3));
            var expanded = weights.Linear(input, path + "ff.net.0.proj").gelu(Approximate.tanh);
            var update = weights.Linear(expanded, path + "ff.net.2");
            if (modulation != null) update.mul_(Param(5));
            rows.add_(update);
        }
    }
}
