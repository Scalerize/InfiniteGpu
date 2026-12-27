using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

/// <summary>Both causal codecs share the residuals and frame-causal attention.
/// The channel-normalized codec reconstructs spatiotemporal subpixels.</summary>
internal sealed class CausalVideoDecoder(ModelWeights weights, CausalVideoSettings config, int tile, CancellationToken ct)
{
    private bool Shuffle => config.Model == "AutoencoderKLHunyuanVideo15";

    internal Tensor Decode(Tensor latents)
    {
        using var scope = NewDisposeScope();
        var scaled = latents / config.ScalingFactor;
        var input = Shuffle ? scaled : Pointwise(scaled, "post_quant_conv");
        var state = Causal(input, "decoder.conv_in.conv");
        if (Shuffle) state.add_(Repeat(input, state.size(1) / input.size(1)));
        void Replace(Tensor next)
        {
            state.Dispose();
            state = next;
        }
        Replace(Residual(state, "decoder.mid_block.resnets.0."));
        Attend(state);
        Replace(Residual(state, "decoder.mid_block.resnets.1."));
        int levels = config.BlockOutChannels.Length;
        for (int level = 0; level < levels; ++level)
        {
            string key = $"decoder.up_blocks.{level}.";
            for (int i = 0; i <= config.LayersPerBlock; ++i)
                Replace(Residual(state, $"{key}resnets.{i}."));
            if (level == levels - 1) break;
            string sampler = key + "upsamplers.0.conv.conv";
            if (Shuffle) Replace(Upsample(state, sampler, level < 2));
            else
            {
                long frames = level >= levels - 3 ? 2 * state.size(2) - 1 : state.size(2);
                Replace(VideoConvolution.Resize(state, frames, 2 * state.size(3), 2 * state.size(4)));
                Replace(Causal(state, sampler));
            }
        }
        Replace(Normalize(state, Shuffle ? "decoder.norm_out" : "decoder.conv_norm_out").silu_());
        return Causal(state, "decoder.conv_out.conv").MoveToOuterDisposeScope();
    }

    private Tensor Normalize(Tensor input, string path)
    {
        if (!Shuffle)
            return nn.functional.group_norm(input, config.NormNumGroups, weights[path + ".weight"], weights[path + ".bias"], 1e-6);
        using var scope = NewDisposeScope();
        var norm = input.square().sum([1L], keepdim: true).sqrt_().clamp_min_(1e-12);
        return (input / norm).mul_(Math.Sqrt(input.size(1))).mul_(weights[path + ".gamma"]).MoveToOuterDisposeScope();
    }

    private static Tensor Repeat(Tensor x, long factor) =>
        x.unsqueeze(2).expand(-1, -1, factor, -1, -1, -1).flatten(1, 2);

    private Tensor Upsample(Tensor x, string sampler, bool temporal)
    {
        using var scope = NewDisposeScope();
        var packed = Causal(x, sampler);
        long repeats = packed.size(1) / x.size(1);
        if (!temporal)
            return Unfold(packed, 1).add_(Unfold(Repeat(x, repeats), 1)).MoveToOuterDisposeScope();

        // The first latent encodes a single frame, followed by pairs of frames.
        var first = Unfold(packed.narrow(2, 0, 1), 1).narrow(1, 0, packed.size(1) / 8);
        first.add_(Repeat(Unfold(x.narrow(2, 0, 1), 1), repeats / 2));
        if (x.size(2) == 1) return first.MoveToOuterDisposeScope();
        var rest = Unfold(packed.narrow(2, 1, packed.size(2) - 1), 2);
        rest.add_(Repeat(Unfold(x.narrow(2, 1, x.size(2) - 1), 2), repeats));
        return cat([first, rest], 2).MoveToOuterDisposeScope();

        static Tensor Unfold(Tensor input, long frames)
        {
            long batch = input.size(0), channels = input.size(1) / (4 * frames), count = input.size(2);
            long h = input.size(3), w = input.size(4);
            return input.reshape(batch, frames, 2, 2, channels, count, h, w)
                .permute(0, 4, 5, 1, 6, 2, 7, 3).reshape(batch, channels, count * frames, h * 2, w * 2);
        }
    }

    private Tensor Residual(Tensor input, string path)
    {
        using var scope = NewDisposeScope();
        ct.ThrowIfCancellationRequested();
        var source = Normalize(input, path + "norm1").silu_();
        var hidden = Causal(source, path + "conv1.conv");
        source.Dispose();
        var normalized = Normalize(hidden, path + "norm2").silu_();
        hidden.Dispose();
        var result = Causal(normalized, path + "conv2.conv");
        var skip = input.size(1) == result.size(1) ? input : Pointwise(input, path + "conv_shortcut.conv");
        return result.add_(skip).MoveToOuterDisposeScope();
    }

    private Tensor Pointwise(Tensor x, string name) => weights.Convolve(x, name, [1, 1, 1], [0, 0, 0]);

    private Tensor Causal(Tensor x, string name) =>
        weights.Filters(name, x.numel() / x.size(1),
            (kernel, bias) => VideoConvolution.Causal(x, kernel, bias, tile, ct, replicate: true));

    private void Attend(Tensor state)
    {
        using var scope = NewDisposeScope();
        const string root = "decoder.mid_block.attentions.0.";
        long area = checked(state.size(3) * state.size(4));
        var input = Shuffle ? Normalize(state, root + "norm").flatten(2).transpose(1, 2)
            : Normalize(state.flatten(2), root + "group_norm").transpose(1, 2);
        var (q, k, v) = Shuffle ? (Project(input, "to_q"), Project(input, "to_k"), Project(input, "to_v"))
            : weights.Triple(input, root + "to_q", root + "to_k", root + "to_v");
        int rows = Math.Min(tile, checked(2 * (int)q.size(-1)));
        var result = state.flatten(2).transpose(1, 2);
        // Every point in a frame can see every point in that frame and all
        // earlier frames. Restrict key/value lengths instead of constructing
        // a dense square attention mask across the video.
        for (long start = 0; start < q.size(1); start += area)
        {
            ct.ThrowIfCancellationRequested();
            using var batch = NewDisposeScope();
            long end = start + area;
            var attended = Neural.AttentionRows(q.narrow(1, start, area), k.narrow(1, 0, end),
                v.narrow(1, 0, end), 1, rows, ct);
            result.narrow(1, start, area).add_(Shuffle ? Project(attended, "proj_out")
                : weights.Linear(attended, root + "to_out.0"));
        }

        // A 1x1x1 convolution is a linear projection on the last dimension.
        Tensor Project(Tensor x, string op) => weights.Filters(root + op, x.numel() / x.size(-1),
            (filter, bias) => weights.Linear(x, filter.flatten(1), bias).transpose(1, 2)).transpose(1, 2);
    }
}
