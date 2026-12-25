using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

internal sealed partial class WanTransformer(ModelWeights weights, WanTransformerConfig config, CancellationToken ct,
    int tile = int.MaxValue)
{
    internal Tensor Prompt(Tensor embedding)
    {
        using var scope = NewDisposeScope();
        var projected = weights.Linear(embedding, "condition_embedder.text_embedder.linear_1");
        return weights.Linear(Neural.Activate(projected, "gelu_new"),
            "condition_embedder.text_embedder.linear_2").MoveToOuterDisposeScope();
    }

    private Tensor Time(int timestep, bool firstFrame)
    {
        using var scope = NewDisposeScope();
        int half = config.FreqDim / 2;
        if (half < 1 || half * 2 != config.FreqDim) throw new InvalidDataException("Invalid time embedding.");
        var phase = arange(half, dtype: ScalarType.Float32).mul_(-Math.Log(10000) / half).exp_().mul_(timestep);
        var position = cat([phase.cos(), phase.sin()]).unsqueeze(0);
        if (firstFrame) position = cat([cat([ones(half), zeros(half)]).unsqueeze(0), position]);
        var hidden = weights.Linear(position, "condition_embedder.time_embedder.linear_1");
        var time = weights.Linear(nn.functional.silu(hidden), "condition_embedder.time_embedder.linear_2");
        return time.unsqueeze(0).MoveToOuterDisposeScope();
    }

    private static Tensor Axes(int frames, int height, int width, int depth)
    {
        int spatial = depth / 6, temporal = depth / 2 - 2 * spatial;
        if (depth % 2 != 0 || spatial == 0) throw new InvalidDataException("Invalid rotary width.");
        Tensor Axis(int length, int pairs, int axis)
        {
            long[] shape = [1, 1, 1, pairs];
            shape[axis] = length;
            var freq = (arange(pairs, dtype: ScalarType.Float64) * (-Math.Log(10000) / pairs)).exp();
            return (arange(length, dtype: ScalarType.Float64).unsqueeze(-1) * freq).view(shape)
                .expand(frames, height, width, pairs);
        }
        return cat([Axis(frames, temporal, 0), Axis(height, spatial, 1), Axis(width, spatial, 2)], -1)
            .reshape(1, -1, 1, depth / 2);
    }

    private void Rotate(Tensor x, Tensor cos, Tensor sin)
    {
        using var scope = NewDisposeScope();
        var pair = x.view(x.size(0), x.size(1), config.NumAttentionHeads, -1, 2).unbind(-1);
        var real = pair[0].mul(cos).sub_(pair[1] * sin);
        pair[1].mul_(cos).add_(pair[0] * sin);
        pair[0].copy_(real);
    }

    private Tensor Rms(Tensor x, string name)
    {
        using var scope = NewDisposeScope();
        return x.mul_(x.square().mean([-1], keepdim: true).add_(config.Eps).rsqrt_()).mul_(weights[name + ".weight"]);
    }

    private Tensor Attention(Tensor x, string key, Tensor cos, Tensor sin, Tensor? prompt = null)
    {
        using var scope = NewDisposeScope();
        var query = Rms(weights.Linear(x, key + ".to_q"), key + ".norm_q");
        Tensor Keys() => Rms(weights.Linear(prompt ?? x, key + ".to_k"), key + ".norm_k");
        Tensor Values() => weights.Linear(prompt ?? x, key + ".to_v");
        var k = prompt is null ? Keys() : weights.Cached(key + ".prompt.keys", Keys);
        var v = prompt is null ? Values() : weights.Cached(key + ".prompt.values", Values);
        if (prompt is null)
        {
            Rotate(query, cos, sin);
            Rotate(k, cos, sin);
        }
        var attended = Attend(query, k, v);
        return weights.Linear(attended, key + ".to_out.0").MoveToOuterDisposeScope();
    }

    internal Tensor Predict(Tensor latent, int time, Tensor text, bool firstFrame)
    {
        using var scope = NewDisposeScope();
        int[] patch = config.PatchSize;
        if (tile < 1 || patch.Length != 3 || patch.Any(x => x < 1) || latent.size(2) % patch[0] != 0 ||
            latent.size(3) % patch[1] != 0 || latent.size(4) % patch[2] != 0)
            throw new InvalidDataException("Incompatible latent and patch sizes.");
        int t = (int)latent.size(2) / patch[0], h = (int)latent.size(3) / patch[1], w = (int)latent.size(4) / patch[2];
        var angles = weights.Cached("rope", () => Axes(t, h, w, config.AttentionHeadDim));
        var cosine = weights.Cached("rope.cos", () => angles.cos().to_type(ScalarType.Float32));
        var sine = weights.Cached("rope.sin", () => angles.sin().to_type(ScalarType.Float32));
        var features = nn.functional.conv3d(latent, weights["patch_embedding.weight"], weights.Optional("patch_embedding.bias"),
            [patch[0], patch[1], patch[2]]).flatten(2).transpose(1, 2).contiguous();
        var state = features.expand(text.size(0), -1, -1);
        int frame = checked(h * w);
        var embedding = Time(time, firstFrame);
        var projected = weights.Linear(nn.functional.silu(embedding), "condition_embedder.time_proj")
            .view(1, embedding.size(1), 6, -1);
        for (int i = 0; i < config.NumLayers; i++)
        {
            ct.ThrowIfCancellationRequested();
            var result = Fuse(state, projected, text, cosine, sine, $"blocks.{i}.", frame);
            state.Dispose();
            state = result;
        }
        var final = (weights["scale_shift_table"] + embedding.unsqueeze(2)).unbind(2);
        var patches = weights.Linear(Modulate(state, final[0], final[1], frame), "proj_out");
        return patches.reshape(state.size(0), t, h, w, patch[0], patch[1], patch[2], -1)
            .permute(0, 7, 1, 4, 2, 5, 3, 6).reshape(state.size(0), -1, latent.size(2), latent.size(3), latent.size(4))
            .MoveToOuterDisposeScope();
    }
}
