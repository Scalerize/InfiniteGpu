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

    private Tensor Time(float timestep, bool firstFrame)
    {
        using var scope = NewDisposeScope();
        int half = config.FreqDim / 2;
        if (half < 1 || half * 2 != config.FreqDim) throw new InvalidDataException("Invalid time embedding.");
        var type = config.NativeProcessing ? ScalarType.Float64 : ScalarType.Float32;
        var phase = arange(half, dtype: type).mul_(-Math.Log(10000) / half).exp_().mul_(timestep);
        var position = cat([phase.cos(), phase.sin()]).to_type(ScalarType.Float32).unsqueeze(0);
        if (firstFrame) position = cat([cat([ones(half), zeros(half)]).unsqueeze(0), position]);
        var hidden = weights.Linear(position, "condition_embedder.time_embedder.linear_1");
        var time = weights.Linear(nn.functional.silu(hidden), "condition_embedder.time_embedder.linear_2");
        return time.unsqueeze(0).MoveToOuterDisposeScope();
    }

    private Tensor Rms(Tensor x, string name)
    {
        using var scope = NewDisposeScope();
        return x.mul_(x.square().mean([-1], keepdim: true).add_(config.Eps).rsqrt_()).mul_(weights[name + ".weight"]);
    }

    private Tensor Attention(Tensor x, string key, Tensor cos, Tensor sin, Tensor? prompt = null, int history = 0)
    {
        using var scope = NewDisposeScope();
        var query = Rms(weights.Linear(x, key + ".to_q"), key + ".norm_q");
        Tensor Keys() => Rms(weights.Linear(prompt ?? x, key + ".to_k"), key + ".norm_k");
        Tensor Values() => weights.Linear(prompt ?? x, key + ".to_v");
        var k = prompt is null ? Keys() : weights.Cached(key + ".prompt.keys", Keys);
        var v = prompt is null ? Values() : weights.Cached(key + ".prompt.values", Values);
        if (prompt is null)
        {
            VideoAttention.Rotate(query, cos, sin, config.NumAttentionHeads);
            VideoAttention.Rotate(k, cos, sin, config.NumAttentionHeads);
        }
        // Clean history can see itself but must never depend on the current noisy
        // block. Recompute the bounded prefix rather than retaining two full video
        // tensors for every layer on a worker.
        var attended = history == 0 ? VideoAttention.Apply(query, k, v, config.NumAttentionHeads, tile, ct)
            : VideoAttention.WithHistory(query, k, v, config.NumAttentionHeads, tile, history, ct);
        return weights.Linear(attended, key + ".to_out.0").MoveToOuterDisposeScope();
    }

    internal Tensor Predict(Tensor latent, float time, Tensor text, bool firstFrame, int history = 0)
    {
        using var scope = NewDisposeScope();
        int[] patch = config.PatchSize;
        if (tile < 1 || patch.Length != 3 || patch.Any(x => x < 1) || latent.size(2) % patch[0] != 0 ||
            latent.size(3) % patch[1] != 0 || latent.size(4) % patch[2] != 0)
            throw new InvalidDataException("Incompatible latent and patch sizes.");
        int t = (int)latent.size(2) / patch[0], h = (int)latent.size(3) / patch[1], w = (int)latent.size(4) / patch[2];
        bool paired = config.VideoStreams?.Paired == true;
        if (history < 0 || history >= t || history > 0 && (firstFrame || paired) ||
            latent.size(0) != (paired ? 2 : 1) || paired && text.size(0) != 2)
            throw new InvalidDataException("Mismatched latent stream dimensions.");
        int columns = paired ? checked(2 * w) : w;
        string position = $"rope.{t}.{h}.{columns}";
        var angles = weights.Cached(position, () => VideoAttention.Grid(t, h, columns, config.AttentionHeadDim));
        var cosine = weights.Cached(position + ".cos", () => angles.cos().to_type(ScalarType.Float32));
        var sine = weights.Cached(position + ".sin", () => angles.sin().to_type(ScalarType.Float32));
        Tensor Patches(int index, string prefix) => weights.Convolve(latent.narrow(0, index, 1),
            prefix + "patch_embedding", [patch[0], patch[1], patch[2]], [0, 0, 0])
            .flatten(2).transpose(1, 2).contiguous();
        var features = Patches(0, "");
        var state = paired ? Combine(features, weights.Linear(Patches(1, "auxiliary."), "auxiliary.proj_in")
                .add_(weights["auxiliary.embeddings." + config.VideoStreams!.Auxiliary]), w)
            : features.expand(text.size(0), -1, -1);
        int frame = checked(h * columns * Math.Max(1, history));
        var embedding = Time(time, firstFrame || history > 0);
        var projected = weights.Linear(nn.functional.silu(embedding), "condition_embedder.time_proj")
            .view(1, embedding.size(1), 6, -1);
        for (int i = 0; i < config.NumLayers; i++)
        {
            ct.ThrowIfCancellationRequested();
            var result = Fuse(state, projected, text, cosine, sine, $"blocks.{i}.", frame,
                paired ? w : 0, history > 0 ? frame : 0);
            state.Dispose();
            state = result;
        }
        if (!paired) return Output(state, "").MoveToOuterDisposeScope();
        var fields = Split(state, w);
        return cat([Output(fields.narrow(0, 0, 1), ""), Output(fields.narrow(0, 1, 1), "auxiliary.")])
            .MoveToOuterDisposeScope();

        Tensor Output(Tensor input, string prefix)
        {
            var final = (weights[prefix + "scale_shift_table"] + embedding.unsqueeze(2)).unbind(2);
            var patches = weights.Linear(Modulate(input, final[0], final[1], frame), prefix + "proj_out");
            return patches.reshape(input.size(0), t, h, w, patch[0], patch[1], patch[2], -1)
                .permute(0, 7, 1, 4, 2, 5, 3, 6).reshape(input.size(0), -1, latent.size(2), latent.size(3), latent.size(4));
        }
    }

    private static Tensor Combine(Tensor left, Tensor right, int columns) =>
        cat([left.reshape(-1, columns, left.size(-1)), right.reshape(-1, columns, right.size(-1))], 1)
            .view(1, -1, left.size(-1));

    private static Tensor Split(Tensor input, int columns) =>
        input.reshape(-1, 2, columns, input.size(-1)).transpose(0, 1).reshape(2, -1, input.size(-1));
}
