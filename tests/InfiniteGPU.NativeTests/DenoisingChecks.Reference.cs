using InfiniteGPU.Pipelines.Diffusion;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

internal static partial class DenoisingChecks
{
    // Deliberately materialize the full per-token timesteps, attention maps and gates.
    // The production path broadcasts two rows and processes independent heads and rows.
    private static Tensor Reference(ModelWeights weights, WanTransformerConfig config, Tensor latent,
        Tensor prompt, int step, bool image)
    {
        using var scope = NewDisposeScope();
        const int time = 3, height = 2, width = 5, cells = time * height * width;
        const int heads = 3, depth = 8;
        Tensor Linear(Tensor x, string key) => nn.functional.linear(x, weights[key + ".weight"], weights[key + ".bias"]);
        Tensor Rms(Tensor x, string key) => x / (x.square().mean([-1], true) + config.Eps).sqrt() * weights[key + ".weight"];
        Tensor Gelu(Tensor x) => 0.5 * x * (1 + (0.7978845608028654 * (x + 0.044715 * x.pow(3))).tanh());
        Tensor Norm(Tensor x) => nn.functional.layer_norm(x, [heads * depth], eps: config.Eps);
        var text = Linear(Gelu(Linear(prompt, "condition_embedder.text_embedder.linear_1")),
            "condition_embedder.text_embedder.linear_2");
        var angles = new float[cells * 4];
        var positions = new float[cells * 12];
        for (int i = 0; i < cells; ++i)
        {
            int frame = i / (height * width);
            angles[4 * i] = frame;
            angles[4 * i + 1] = frame / 100f;
            angles[4 * i + 2] = i / width % height;
            angles[4 * i + 3] = i % width;
            for (int j = 0; j < 6; j++)
            {
                float phase = image && frame == 0 ? 0 : step * MathF.Exp(j * (float)(-Math.Log(10000) / 6));
                positions[12 * i + j] = MathF.Cos(phase);
                positions[12 * i + 6 + j] = MathF.Sin(phase);
            }
        }
        var angles3d = tensor(angles).view(1, cells, 1, 4);
        var embedding = Linear(nn.functional.silu(Linear(tensor(positions).view(1, cells, 12),
            "condition_embedder.time_embedder.linear_1")), "condition_embedder.time_embedder.linear_2");
        var gates = Linear(nn.functional.silu(embedding), "condition_embedder.time_proj").view(1, cells, 6, heads * depth);

        Tensor Rotate(Tensor x)
        {
            var pair = x.unbind(-1);
            return stack([pair[0] * angles3d.cos() - pair[1] * angles3d.sin(),
                pair[1] * angles3d.cos() + pair[0] * angles3d.sin()], -1).flatten(3);
        }

        Tensor Attend(Tensor x, string key, Tensor? condition = null)
        {
            Tensor Project(Tensor value, string name, bool normalized)
            {
                var y = Linear(value, key + ".to_" + name);
                if (normalized) y = Rms(y, key + ".norm_" + name);
                return y.view(value.size(0), value.size(1), heads, depth);
            }
            var q = Project(x, "q", true);
            var k = Project(condition ?? x, "k", true);
            if (condition is null)
            {
                q = Rotate(q.view(x.size(0), cells, heads, depth / 2, 2));
                k = Rotate(k.view(x.size(0), cells, heads, depth / 2, 2));
            }
            var v = Project(condition ?? x, "v", false);
            var probabilities = (q.transpose(1, 2).matmul(k.permute(0, 2, 3, 1)) / Math.Sqrt(depth)).softmax(-1);
            var context = probabilities.matmul(v.transpose(1, 2)).transpose(1, 2).flatten(2);
            return Linear(context, key + ".to_out.0");
        }

        var state = nn.functional.conv3d(latent, weights["patch_embedding.weight"], weights["patch_embedding.bias"],
            [1, 2, 1]).flatten(2).transpose(1, 2).repeat(text.size(0), 1, 1);
        for (int i = 0; i < config.NumLayers; ++i)
        {
            string root = $"blocks.{i}.";
            var factors = (gates + weights[root + "scale_shift_table"]).unbind(2);
            state = state + factors[2] * Attend(Norm(state) * (1 + factors[1]) + factors[0], root + "attn1");
            var cross = weights.Has(root + "norm2.weight") ? Norm(state) * weights[root + "norm2.weight"] +
                weights[root + "norm2.bias"] : state;
            state = state + Attend(cross, root + "attn2", text);
            var input = Norm(state) * (1 + factors[4]) + factors[3];
            state = state + factors[5] * Linear(Gelu(Linear(input, root + "ffn.net.0.proj")), root + "ffn.net.2");
        }
        var final = (weights["scale_shift_table"] + embedding.unsqueeze(2)).unbind(2);
        var patches = Linear(Norm(state) * (1 + final[1]) + final[0], "proj_out");
        return patches.view(text.size(0), time, height, width, 2, 3).permute(0, 5, 1, 2, 4, 3)
            .reshape(text.size(0), 3, time, height * 2, width).MoveToOuterDisposeScope();
    }
}
