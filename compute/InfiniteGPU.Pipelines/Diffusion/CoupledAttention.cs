using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

/// <summary>Dense attention and the linear KᵀV path share projections and
/// normalization. Audio and video cross-attention use time in seconds.</summary>
internal sealed class CoupledAttention(ModelWeights weights, AudioVideoTransformer config, int tile, CancellationToken ct)
{
    internal sealed record Rotation(Tensor Cosine, Tensor Sine)
    {
        internal static Rotation FromAngles(Tensor angles) =>
            new(angles.cos().to_type(ScalarType.Float32), angles.sin().to_type(ScalarType.Float32));

        internal void Apply(Tensor x, int heads) => VideoAttention.Rotate(x, Cosine, Sine, heads);
    }

    internal Rotation Time(Tensor seconds)
    {
        int half = config.AudioHeadWidth / 2;
        var index = -arange(half, dtype: ScalarType.Float32) / half;
        var rate = full([half], 10000f).pow(index);
        return Rotation.FromAngles(seconds.reshape(1, -1, 1, 1) * AudioVideoTransformer.TokensPerSecond * rate);
    }

    internal Tensor Visual(Tensor input, string root, Rotation phase, bool dense)
    {
        using var scope = NewDisposeScope();
        int dim = (dense ? 2 : 1) * config.HeadWidth, heads = config.Width / dim;
        var chunks = weights.Linear(input, root + "qkv").chunk(3, -1);
        var q = weights.Normalize(chunks[0], root + "q_norm", true, 1e-5);
        var k = weights.Normalize(chunks[1], root + "k_norm", true, 1e-5);
        var v = chunks[2];
        phase.Apply(q, heads);
        phase.Apply(k, heads);
        var output = dense ? VideoAttention.Apply(q, k, v, heads, tile, ct) :
            LinearAttention(input, root, q, k, v, heads, dim);
        output.mul_(weights.Linear(input, root + "output_gate").sigmoid_());
        return weights.Linear(output, root + "proj").MoveToOuterDisposeScope();
    }

    private Tensor LinearAttention(Tensor input, string root, Tensor q, Tensor k, Tensor v, int heads, int dim)
    {
        using var scope = NewDisposeScope();
        var gate = weights.Linear(input, root + "beta_proj").sigmoid_().unsqueeze(-1);
        Tensor Split(Tensor x) => x.view(1, x.size(1), heads, dim);
        var keys = Split(k).mul_(gate).transpose(1, 2);
        var values = Split(v).transpose(1, 2);
        var product = matmul(keys.transpose(-2, -1), values);
        var attended = matmul(Split(q).transpose(1, 2), product);
        var output = weights.Normalize(attended, root + "o_norm", true, 1e-5);
        return output.transpose(1, 2).reshape(input.shape).MoveToOuterDisposeScope();
    }

    internal Tensor Text(Tensor input, Tensor context, string root)
    {
        using var scope = NewDisposeScope();
        var q = weights.Normalize(weights.Linear(input, root + "q_linear"), root + "q_norm", true, 1e-6);
        var kv = weights.Linear(context, root + "kv_linear").chunk(2, -1);
        var k = weights.Normalize(kv[0], root + "k_norm", true, 1e-6);
        var result = VideoAttention.Apply(q, k, kv[1], config.Width / config.HeadWidth, tile, ct);
        return weights.Linear(result, root + "proj").MoveToOuterDisposeScope();
    }

    internal Tensor Gated(Tensor input, Tensor context, string root, Rotation? queryTime = null, Rotation? keyTime = null)
    {
        using var scope = NewDisposeScope();
        int dim = config.AudioHeadWidth, heads = config.AudioWidth / dim;
        Tensor Project(Tensor x, string key)
        {
            var fields = weights.Linear(x, root + key).view(1, x.size(1), heads, dim);
            return weights.Normalize(fields, root + key + "_norm", true, config.AudioEpsilon).flatten(2);
        }
        var q = Project(input, "q");
        var k = Project(context, "k");
        queryTime?.Apply(q, heads);
        keyTime?.Apply(k, heads);
        var v = weights.Linear(context, root + "v");
        var output = VideoAttention.Apply(q, k, v, heads, tile, ct);
        var gate = weights.Linear(input, root + "head_gate").sigmoid_().mul_(2).unsqueeze(-1);
        output.view(1, input.size(1), heads, dim).mul_(gate);
        return weights.Linear(output, root + "out").MoveToOuterDisposeScope();
    }
}
