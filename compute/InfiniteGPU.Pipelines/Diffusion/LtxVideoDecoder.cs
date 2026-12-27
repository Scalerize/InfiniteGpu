using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Pipelines.Runtime;
using TorchSharp;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

/// <summary>Subpixel reconstruction with per-location channel RMS. Each level drops
/// the extra first temporal sample, so an input of F frames becomes 1 + (F - 1) * stride.</summary>
internal sealed class LtxVideoDecoder(ModelWeights weights, LtxVideoSettings config, int tile, CancellationToken ct)
{
    internal Tensor Decode(Tensor latents)
    {
        using var scope = NewDisposeScope();
        Tensor Vector(string name) => weights[name].view(1, -1, 1, 1, 1);
        var state = latents.mul(Vector("latents_std")).div_(config.ScalingFactor).add_(Vector("latents_mean"));
        void Replace(Tensor next)
        {
            state.Dispose();
            state = next;
        }
        void Residuals(string root, int count)
        {
            for (int i = 0; i < count; ++i)
            {
                ct.ThrowIfCancellationRequested();
                string path = $"{root}resnets.{i}.";
                using var first = Filter(state, path + "conv1.conv", activate: true);
                Replace(Filter(first, path + "conv2.conv", activate: true).add_(state));
            }
        }

        Replace(Filter(state, "decoder.conv_in.conv"));
        Residuals("decoder.mid_block.", config.DecoderLayersPerBlock[^1]);
        for (int i = 0; i < config.UpsampleType.Length; i++)
        {
            string root = $"decoder.up_blocks.{i}.";
            int index = config.UpsampleType.Length - 1 - i;
            Replace(Upsample(state, root + "upsamplers.0.conv.conv", config.UpsampleType[i],
                config.UpsampleResidual[index]));
            Residuals(root, config.DecoderLayersPerBlock[index]);
        }
        Replace(Filter(state, "decoder.conv_out.conv", activate: true));
        return Shuffle(state, 1, config.PatchSize, transposePatch: true).MoveToOuterDisposeScope();
    }

    private Tensor Filter(Tensor input, string name, bool activate = false) =>
        weights.Filters(name, input.numel() / input.size(1), (kernel, bias) =>
            VideoConvolution.Temporal(input, kernel, bias, tile, ct, config.DecoderCausal, PaddingModes.Replicate,
                config.DecoderSpatialPaddingMode == "zeros" ? PaddingModes.Constant : PaddingModes.Reflect,
                activate ? Activate : null));

    private static Tensor Activate(Tensor x)
    {
        using var scope = NewDisposeScope();
        var scale = x.square().mean([1L], keepdim: true).add_(1e-8).sqrt_();
        return x.div(scale).silu_().MoveToOuterDisposeScope();
    }

    private Tensor Upsample(Tensor x, string name, string kind, bool residual)
    {
        using var scope = NewDisposeScope();
        int t = kind == "spatial" ? 1 : 2, s = kind == "temporal" ? 1 : 2;
        var result = Shuffle(Filter(x, name), t, s);
        if (residual)
        {
            var skip = Shuffle(x, t, s);
            result.add_(skip.repeat(1, result.size(1) / skip.size(1), 1, 1, 1));
        }
        return result.MoveToOuterDisposeScope();
    }

    private static Tensor Shuffle(Tensor x, int t, int s, bool transposePatch = false)
    {
        using var scope = NewDisposeScope();
        long frames = x.size(2), height = x.size(3), width = x.size(4);
        var fields = x.reshape(1, -1, t, s, s, frames, height, width);
        // The output projection uses column-major patches. Intermediate upsamplers
        // use row-major patches, with the time factor on the outermost axis.
        var pixels = fields.permute(0, 1, 5, 2, 6, transposePatch ? 4 : 3, 7, transposePatch ? 3 : 4)
            .reshape(1, -1, frames * t, height * s, width * s);
        return pixels.narrow(2, t - 1, (frames - 1) * t + 1).MoveToOuterDisposeScope();
    }
}
