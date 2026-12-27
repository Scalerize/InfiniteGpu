using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;
using Approximate = TorchSharp.Modules.GELU.Approximate;

namespace InfiniteGPU.Pipelines.Diffusion;

/// <summary>Text tokens and image patches share attention and the feed-forward layer.
/// Their adaptive affine coefficients and residual gates are independent.</summary>
internal sealed class JointVideoTransformer(ModelWeights weights, JointAttentionSettings config,
    int tile, CancellationToken ct)
{
    internal Tensor Predict(Tensor latent, int time, Tensor text)
    {
        using var scope = NewDisposeScope();
        int patch = config.PatchSize;
        if (tile < 1 || patch < 1 || latent.size(3) % patch != 0 || latent.size(4) % patch != 0)
            throw new InvalidDataException("Incompatible joint transformer patch dimensions.");
        int frames = (int)latent.size(1), height = (int)latent.size(3) / patch, width = (int)latent.size(4) / patch;
        var angles = weights.Cached("rope", () => Angles(frames, height, width));
        var cosine = weights.Cached("rope.cos", angles.cos);
        var sine = weights.Cached("rope.sin", angles.sin);
        var prompt = weights.Cached("prompt", () => weights.Linear(text, "patch_embed.text_proj"));
        var image = weights.Convolve(latent.squeeze(0), "patch_embed.proj", [patch, patch], [0, 0])
            .flatten(2).transpose(1, 2).reshape(1, frames * (long)height * width, -1);
        var state = cat([prompt, image.expand(text.size(0), -1, -1)], 1);
        var activation = TimeActivation(time);
        for (int i = 0; i < config.NumLayers; ++i)
        {
            ct.ThrowIfCancellationRequested();
            string layer = $"transformer_blocks.{i}.";
            Residual(state, activation, text.size(1), layer + "norm1",
                input => Attention(input, layer + "attn1.", text.size(1), cosine, sine));
            Residual(state, activation, text.size(1), layer + "norm2",
                input => Neural.TransformRows(input, tile, ct, (part, _) =>
                    weights.Linear(weights.Linear(part, layer + "ff.net.0.proj").gelu(Approximate.tanh),
                        layer + "ff.net.2")));
        }
        var tokens = state.narrow(1, text.size(1), image.size(1));
        var output = weights.Norm(tokens, "norm_final", config.NormEps);
        var shift = weights.Linear(activation, "norm_out.linear").view(1, 2, -1).unbind(1);
        var adapted = weights.Norm(output, "norm_out.norm", config.NormEps).mul_(1 + shift[1]).add_(shift[0]);
        return weights.Linear(adapted, "proj_out")
            .reshape(text.size(0), frames, height, width, config.InChannels, patch, patch)
            .permute(0, 1, 4, 2, 5, 3, 6)
            .reshape(text.size(0), frames, config.InChannels, latent.size(3), latent.size(4))
            .MoveToOuterDisposeScope();
    }

    private Tensor TimeActivation(int time)
    {
        int half = checked(config.NumAttentionHeads * config.AttentionHeadDim / 2);
        var phase = arange(half, dtype: ScalarType.Float32).mul_(-Math.Log(10000))
            .div_(half - config.FreqShift).exp_().mul_(time);
        var position = config.FlipSinToCos ? cat([phase.cos(), phase.sin()]) : cat([phase.sin(), phase.cos()]);
        var projection = weights.Linear(position.unsqueeze(0), "time_embedding.linear_1");
        return nn.functional.silu(weights.Linear(nn.functional.silu(projection), "time_embedding.linear_2"));
    }

    private void Residual(Tensor state, Tensor activation, long text, string name, Func<Tensor, Tensor> transform)
    {
        using var scope = NewDisposeScope();
        var scales = weights.Linear(activation, name + ".linear").view(1, 6, -1).unbind(1);
        var input = weights.Norm(state, name + ".norm", config.NormEps);
        long patches = state.size(1) - text;
        input.narrow(1, 0, text).mul_(1 + scales[4]).add_(scales[3]);
        input.narrow(1, text, patches).mul_(1 + scales[1]).add_(scales[0]);
        var delta = transform(input);
        delta.narrow(1, 0, text).mul_(scales[5]);
        delta.narrow(1, text, patches).mul_(scales[2]);
        state.add_(delta);
    }

    private Tensor Attention(Tensor input, string name, long text, Tensor cosine, Tensor sine)
    {
        using var scope = NewDisposeScope();
        int heads = config.NumAttentionHeads;
        Tensor Project(string projection)
        {
            using var branch = NewDisposeScope();
            var split = weights.Linear(input, name + "to_" + projection)
                .view(input.size(0), input.size(1), heads, config.AttentionHeadDim);
            var normalized = weights.Norm(split, name + "norm_" + projection, 1e-6).view(input.shape);
            VideoAttention.Rotate(normalized.narrow(1, text, input.size(1) - text), cosine, sine, heads);
            return normalized.MoveToOuterDisposeScope();
        }
        var attended = VideoAttention.Apply(Project("q"), Project("k"), weights.Linear(input, name + "to_v"),
            heads, tile, ct);
        return weights.Linear(attended, name + "to_out.0").MoveToOuterDisposeScope();
    }

    private Tensor Angles(int frames, int height, int width)
    {
        int depth = config.AttentionHeadDim;
        if (depth < 16 || depth % 16 != 0) throw new InvalidDataException("Incompatible rotary embedding.");
        int h = config.SampleHeight / config.PatchSize, w = config.SampleWidth / config.PatchSize;
        int spanH = h, spanW = w;
        if ((long)height * w > (long)width * h) spanW = (int)Math.Round((double)h / height * width);
        else spanH = (int)Math.Round((double)w / width * height);

        Tensor Axis(int length, int basis, int span)
        {
            double first = Math.Round((basis - span) / 2d);
            return linspace(first, (first + span) * (length - 1) / length, length, dtype: ScalarType.Float32);
        }

        return VideoAttention.Angles(Axis(frames, frames, frames), Axis(height, h, spanH), Axis(width, w, spanW),
            [depth / 4, 3 * depth / 8, 3 * depth / 8], 10000);
    }
}
