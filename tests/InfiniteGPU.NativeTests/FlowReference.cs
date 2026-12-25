using InfiniteGPU.Compute.Models;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

/// <summary>Dense oracle for small grids. Materialize all scores here, independent of SDPA,
/// activation serialization, grouping policy, and the worker's tiled residual updates.</summary>
internal static class FlowReference
{
    internal static Tensor Calculate(ModelWeights weights, FlowConfiguration c, string prefix, Tensor image, long seed)
    {
        using var scope = NewDisposeScope();
        using var random = new Generator((ulong)seed, CPU);
        var noise = randn(1, c.NumLatent, c.DimLatent, generator: random);
        int count = c.NumLatent / c.PatchSize;
        Tensor Transfer(Tensor x, string path)
        {
            var product = x.matmul(weights[prefix + path + ".weight"].transpose(-1, -2));
            return weights.Optional(prefix + path + ".bias") is { } intercept ? product + intercept : product;
        }

        Tensor Rms(Tensor x, string path, double epsilon = 1e-6) =>
            x / (x.pow(2).sum(-1, keepdim: true) / x.size(-1) + epsilon).sqrt() * weights[prefix + path + ".scale"];

        var projected = Transfer(image, "cond_embedder.y_proj.fc1");
        var gelu = projected * .5 * (1 + ((projected + .044715 * projected.pow(3)) * Math.Sqrt(2 / Math.PI)).tanh());
        var condition = Transfer(gelu, "cond_embedder.y_proj.fc2");
        var patches = cat(noise.chunk(c.PatchSize, 1), -1);
        var latent = Transfer(patches, "z_proj") + weights[prefix + "pos_mtx"];
        var steps = new List<Tensor>();

        void AddStep(string key, int repeats, double time)
        {
            if (repeats == 0) return;
            var path = "time_embedder_dict." + key;
            var angle = weights[prefix + path + ".freqs"] * time;
            var basis = cat([angle.cos(), angle.sin()]).unsqueeze(0);
            var x = Transfer(basis, path + ".mlp.0");
            var embedding = Transfer(x * x.sigmoid(), path + ".mlp.2");
            steps.Add(embedding.repeat(repeats, 1));
        }

        AddStep("time_start", c.TimeStartTokens, c.TimeEpsilon);
        AddStep("time_end", c.TimeEndTokens, 1);
        AddStep("time_delta", c.TimeDeltaTokens, 1 - c.TimeEpsilon);
        var state = cat([latent, condition], 1);
        if (steps.Count != 0) state = cat([state, (cat(steps.ToArray()) + weights[prefix + "cond_pos_mtx"]).unsqueeze(0)], 1);
        int width = c.HiddenSize / c.NumHeads;
        Tensor Heads(Tensor x) => x.reshape(-1, c.NumHeads, width).transpose(0, 1);
        for (int i = 0; i < c.NumSharedBlocks; ++i)
        {
            var p = $"shared_blocks.{i}.";
            var packed = Transfer(Rms(state, p + "norm1"), p + "attn.linear_qkv").chunk(3, -1);
            var q = Heads(Rms(packed[0], p + "attn.rmsnorm_q", 1e-8));
            var k = Heads(Rms(packed[1], p + "attn.rmsnorm_k", 1e-8));
            var v = Heads(packed[2]);
            var scores = q.bmm(k.transpose(-1, -2)) / Math.Sqrt(width);
            var attended = scores.softmax(-1).bmm(v).transpose(0, 1).reshape(state.shape);
            state = state + Transfer(attended, p + "attn.linear_out") * weights[prefix + p + "attn_scale"];
            var normalized = Rms(state, p + "norm2");
            var gate = Transfer(normalized, p + "mlp.w1");
            var hidden = gate * gate.sigmoid() * Transfer(normalized, p + "mlp.w3");
            state = state + Transfer(hidden, p + "mlp.w2") * weights[prefix + p + "mlp_scale"];
        }
        var result = Transfer(Rms(state.narrow(1, 0, count), "modality_final_layers.0.norm"),
            "modality_final_layers.0.linear");
        var velocity = cat(result.chunk(c.PatchSize, -1), 1);
        return ((noise + velocity * (1 - c.TimeEpsilon)) * c.LatentStd + c.LatentMean).MoveToOuterDisposeScope();
    }
}
