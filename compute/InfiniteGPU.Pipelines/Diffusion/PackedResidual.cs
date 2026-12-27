using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

/// <summary>Rotate split halves of the prefix for each head. Channels outside
/// the three-axis rotary prefix remain unchanged.</summary>
internal readonly record struct PartialRotation(Tensor Cosine, Tensor Sine)
{
    internal static PartialRotation Create(Tensor positions, int pairs, double theta)
    {
        using var scope = NewDisposeScope();
        var rates = tensor(Enumerable.Range(0, pairs).Select(i =>
            1f / MathF.Pow((float)theta, (float)i / pairs)).ToArray());
        var angles = (positions.unsqueeze(-1) * rates).view(1, -1, 1, 3 * pairs);
        return new(angles.cos().MoveToOuterDisposeScope(), angles.sin().MoveToOuterDisposeScope());
    }

    internal void Apply(Tensor heads)
    {
        using var scope = NewDisposeScope();
        var parts = heads.narrow(3, 0, Cosine.size(-1) * 2).chunk(2, 3);
        var real = parts[0].mul(Cosine).sub_(parts[1] * Sine);
        parts[1].mul_(Cosine).add_(parts[0] * Sine);
        parts[0].copy_(real);
    }
}

/// <summary>Shared residual implementation for the text refiner, timestamped
/// sequence and RGB patch decoder. Each uses a different modulation source.</summary>
internal sealed class PackedResidual(ModelWeights weights, int heads, int tile, CancellationToken ct, bool stacked = false)
{
    private const double Epsilon = PackedGeometry.Epsilon;

    internal void Apply(Tensor state, string path, PartialRotation? rotary = null, Tensor? clock = null,
        Tensor? rows = null, bool decoder = false, PatchWindows? windows = null)
    {
        using var layer = NewDisposeScope();
        ct.ThrowIfCancellationRequested();
        var tables = clock is null ? null : weights.Linear(clock, path + "adaln_proj.linear")
            .view(-1, 6, state.size(-1)).unbind(1);
        using (var attention = NewDisposeScope())
        {
            var input = weights.Normalize(state, path + "norm1", true, Epsilon);
            var update = Attend(Modulate(input, 0, rows), path + "attn.", rotary, decoder, windows);
            state.add_(Gate(update, 2, rows));
        }
        for (long start = 0; start < state.size(1); start += tile)
        {
            ct.ThrowIfCancellationRequested();
            using var batch = NewDisposeScope();
            long count = Math.Min(tile, state.size(1) - start);
            var target = state.narrow(1, start, count);
            var indices = rows?.narrow(0, start, count);
            var input = weights.Normalize(target, path + "norm2", true, Epsilon);
            var pair = weights.Linear(Modulate(input, 3, indices), path + "ff.net.0.proj").chunk(2, -1);
            var output = weights.Linear(pair[stacked ? 1 : 0] * nn.functional.silu(pair[stacked ? 0 : 1]), path + "ff.net.2");
            target.add_(Gate(output, 5, indices));
        }

        Tensor Modulate(Tensor x, int first, Tensor? indices) => tables == null ? x :
            x.mul_(1 + tables[first + 1].index_select(0, indices!)).add_(tables[first].index_select(0, indices!));

        Tensor Gate(Tensor x, int index, Tensor? indices) => decoder
            ? x.mul_(weights[path + (index == 2 ? "scale1" : "scale2")])
            : tables == null ? x : x.mul_(tables[index].index_select(0, indices!));
    }

    private Tensor Attend(Tensor x, string root, PartialRotation? rotary, bool decoder, PatchWindows? windows)
    {
        using var scope = NewDisposeScope();
        (Tensor q, Tensor k, Tensor v) = stacked ? Joined() : weights.Triple(x, root + "to_q", root + "to_k", root + "to_v");
        (Tensor, Tensor, Tensor) Joined()
        {
            var combined = weights.Linear(x, root + "qkv_proj");
            if (windows != null)
            {
                var views = combined.view(x.size(0), x.size(1), heads, 3, -1).unbind(3);
                return (views[0].reshape(x.shape), views[1].reshape(x.shape), views[2].reshape(x.shape));
            }
            var parts = combined.chunk(3, -1);
            return (parts[0], parts[1], parts[2]);
        }
        Tensor Split(Tensor values, string name)
        {
            var view = values.view(values.size(0), values.size(1), heads, -1);
            var result = decoder ? view * view.square().mean([-1L], keepdim: true).add_(Epsilon).rsqrt()
                : weights.Normalize(view, root + "norm_" + name, true, Epsilon);
            rotary?.Apply(result);
            return result.view(values.shape);
        }
        var attended = windows == null
            ? VideoAttention.Apply(Split(q, "q"), Split(k, "k"), v, heads, tile, ct)
            : windows.Attend(Split(q, "q"), Split(k, "k"), v, heads, tile, ct);
        return weights.Linear(attended, root + "to_out.0").MoveToOuterDisposeScope();
    }
}
