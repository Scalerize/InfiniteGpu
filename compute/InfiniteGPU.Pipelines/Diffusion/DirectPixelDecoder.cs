using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

/// <summary>Direct readout of final transformer features. The first latent
/// in each native five-row group yields one frame, every other row four.</summary>
internal sealed class DirectPixelDecoder(ModelWeights weights, PatchDecoderSettings config, int tile, CancellationToken ct)
{
    internal Tensor Decode(Tensor features, RenderSize size)
    {
        using var scope = NewDisposeScope();
        int frames = checked((int)features.size(2));
        int height = size.Height / PatchDecoder.Spatial, width = size.Width / PatchDecoder.Spatial;
        int dim = checked(config.DecoderAttentionHeadDim * config.DecoderNumAttentionHeads);
        int blocks = checked((frames + PatchDecoder.PerClip - 1) / PatchDecoder.PerClip);
        int tokens = checked(frames * height * width);
        const int patch = PackedGeometry.Patch;
        Tensor Initial()
        {
            using var input = NewDisposeScope();
            var source = features.permute(0, 2, 3, 4, 1).reshape(1, -1, features.size(1));
            var expanded = weights.Linear(source, "decoder.feature_expand")
                .view(1, frames, height / patch, width / patch, patch, patch, dim)
                .permute(0, 1, 2, 4, 3, 5, 6).reshape(1, tokens, dim);
            var registers = cat([weights["decoder.register_tokens"], zeros_like(expanded.narrow(1, 0, 1))], 1)
                .repeat(1, blocks, 1);
            return cat([expanded, registers], 1).MoveToOuterDisposeScope();
        }
        var state = Initial();
        var windows = new PatchWindows?[2];
        var transformer = new PackedResidual(weights, config.DecoderNumAttentionHeads, tile, ct, stacked: true);
        for (int i = 0; i < config.DecoderNumLayers; ++i)
        {
            ct.ThrowIfCancellationRequested();
            // The exported head contains the last N layers of an even-depth decoder.
            int parity = (i + config.DecoderNumLayers) % 2;
            var layout = windows[parity] ??= new PatchWindows(frames, height, width,
                config.DecoderNumRegisterTokens + 1, config.DecoderAttentionHeadDim / 8,
                config.DecoderRopeTheta, parity != 0);
            transformer.Apply(state, $"decoder.transformer_blocks.{i}.", layout.Rotation, decoder: true, windows: layout);
        }
        var output = empty([1, 3, size.Frames, size.Height, size.Width], dtype: ScalarType.Float32);
        const int side = PatchDecoder.Spatial;
        int start = 0;
        for (int i = 0; i < frames && start < size.Frames; ++i)
        {
            ct.ThrowIfCancellationRequested();
            using var chunk = NewDisposeScope();
            bool first = i % PatchDecoder.PerClip == 0;
            int span = first ? 1 : PatchDecoder.Temporal;
            var x = state.narrow(1, i * height * width, height * width);
            var norm = weights.Norm(x, "decoder.norm_out", config.DecoderNormEps);
            var pixels = weights.Linear(norm, first ? "decoder.first_frame_proj_out" : "decoder.proj_out")
                .view(1, height, width, 3, span, side, side).permute(0, 3, 4, 1, 5, 2, 6)
                .reshape(1, 3, span, size.Height, size.Width);
            int count = Math.Min(span, size.Frames - start);
            output.narrow(2, start, count).copy_(pixels.narrow(2, 0, count));
            start += count;
        }
        if (start != size.Frames) throw new InvalidDataException("Incomplete direct pixel projection.");
        return PatchVideoDecoder.Color(output).MoveToOuterDisposeScope();
    }
}
