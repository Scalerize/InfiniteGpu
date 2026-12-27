using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

internal sealed class PatchVideoDecoder(ModelWeights weights, PatchDecoderSettings config, int tile, CancellationToken ct)
{
    private readonly PackedResidual _blocks = new(weights, config.DecoderNumAttentionHeads, tile, ct);

    private PartialRotation Positions(int frames, int height, int width)
    {
        using var scope = NewDisposeScope();
        Tensor Axis(int length, int axis)
        {
            long[] shape = [1, 1, 1];
            shape[axis] = length;
            var grid = (arange(length, dtype: ScalarType.Float32) + 0.5) / length * 2 - 1;
            return grid.view(shape).expand(frames, height, width);
        }
        var grid = stack([Axis(frames, 0), Axis(height, 1), Axis(width, 2)], -1).reshape(-1, 3);
        var suffix = zeros([config.DecoderNumRegisterTokens + 1, 3], dtype: ScalarType.Float32);
        var rotation = PartialRotation.Create(cat([grid, suffix], 0) * (2 * Math.PI),
            config.DecoderAttentionHeadDim / 8, config.DecoderRopeTheta);
        return new(rotation.Cosine.MoveToOuterDisposeScope(), rotation.Sine.MoveToOuterDisposeScope());
    }

    private Tensor DecodeWindow(Tensor latent, PartialRotation positions)
    {
        using var scope = NewDisposeScope();
        long frames = latent.size(2), height = latent.size(3), width = latent.size(4);
        var input = latent.permute(0, 2, 3, 4, 1).reshape(1, -1, latent.size(1));
        var patches = weights.Linear(input, "decoder.proj_in");
        var cls = zeros_like(patches.narrow(1, 0, 1));
        var state = cat([patches, weights["decoder.register_tokens"], cls], 1);
        for (int i = 0; i < config.DecoderNumLayers; ++i)
            _blocks.Apply(state, $"decoder.transformer_blocks.{i}.", positions, decoder: true);
        var normalized = weights.Norm(state.narrow(1, 0, input.size(1)), "decoder.norm_out", config.DecoderNormEps);
        var output = weights.Linear(normalized, "decoder.proj_out");
        const int time = PatchDecoder.Temporal, side = PatchDecoder.Spatial;
        return output.view(1, frames, height, width, 3, time, side, side).permute(0, 4, 1, 5, 2, 6, 3, 7)
            .reshape(1, 3, frames * time, height * side, width * side).MoveToOuterDisposeScope();
    }

    internal Tensor Decode(Tensor latents, RenderSize size)
    {
        using var scope = NewDisposeScope();
        const int clip = PatchDecoder.Clip, stride = PatchDecoder.PerClip, tail = PatchDecoder.Tail;
        const int skip = stride * PatchDecoder.Temporal - clip;
        const int span = stride + PatchDecoder.Overlap;
        var source = latents * Channels(config.LatentsStd) + Channels(config.LatentsMean);
        var features = weights.Convolve(source, "post_quant_conv", [1, 1, 1], [0, 0, 0]);
        int count = PatchDecoder.Clips(size.Frames);
        var positions = Positions(span, checked((int)features.size(3)), checked((int)features.size(4)));
        var output = empty([1, 3, checked(count * clip + tail), size.Height, size.Width], dtype: ScalarType.Float32);
        var ramp = (arange(tail, dtype: ScalarType.Float32) / tail).view(1, 1, tail, 1, 1);
        for (int i = 0; i < count; ++i)
        {
            ct.ThrowIfCancellationRequested();
            using var window = NewDisposeScope();
            var decoded = DecodeWindow(features.narrow(2, i * stride, span), positions);
            var main = decoded.narrow(2, skip, clip);
            if (i > 0)
            {
                var previous = output.narrow(2, i * clip, tail);
                main.narrow(2, 0, tail).mul_(ramp).add_(previous * (1 - ramp));
            }
            output.narrow(2, i * clip, clip).copy_(main);
            output.narrow(2, (i + 1) * clip, tail).copy_(decoded.narrow(2, decoded.size(2) - tail, tail));
        }
        return Color(output.narrow(2, 0, size.Frames)).MoveToOuterDisposeScope();
    }

    private static Tensor Channels(float[] values) => tensor(values).view(1, -1, 1, 1, 1);

    internal static Tensor Color(Tensor result)
    {
        result.mul_(Channels([0.229f, 0.224f, 0.225f])).add_(Channels([0.485f, 0.456f, 0.406f]));
        return result.clamp_(0, 1).mul_(2).sub_(1);
    }
}
