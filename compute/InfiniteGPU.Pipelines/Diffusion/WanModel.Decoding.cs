using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

internal sealed partial class WanModel
{
    private int Total => stage.Parameters.Partition?.Stages.Sum(s => s.Count) ?? 3;

    // Legacy assignments contained three blocks, then one per text layer. Only the
    // version with independent decoder levels supplies text metadata on every stage.
    public int DecoderBlocks
    {
        get
        {
            if (Total == 3 || _text == null) return 1;
            int blocks = checked(Total - _text.NumLayers - 2);
            if (blocks == 1 || blocks == checked(_vae.DimMult.Length + 2)) return blocks;
            throw new InvalidDataException("Incompatible decoder block count.");
        }
    }

    public int DenoiseBlock => checked(Total - DecoderBlocks - 1);
    private int FirstDecoder => Math.Max(0, stage.Start - DenoiseBlock - 1);

    private long[] DecoderInput
    {
        get
        {
            if (FirstDecoder == 0) return [1, _vae.ZDim, Frames, Height, Width];
            int levels = _vae.DimMult.Length;
            int index = FirstDecoder - 1;
            if (levels < 1 || index > levels) throw new InvalidDataException("Invalid decoder resolution.");
            string name = index == levels ? "vae.decoder.conv_out.weight" :
                $"vae.decoder.up_blocks.{index}.resnets.0.conv1.weight";
            var kernel = stage.Weights.Describe(name).Dimensions;
            if (kernel.Length != 5 || kernel[1] < 1) throw new InvalidDataException("Incompatible volume input.");
            int spatial = 1;
            for (int i = 0; i < Math.Min(index, levels - 1); i++) spatial = checked(spatial * 2);
            int temporal = VideoDecoder.TemporalScale(_vae.ScaleFactorTemporal, index, _vae.TemperalDownsample);
            return [1, kernel[1], checked((Frames - 1L) * temporal + 1), checked(Height * spatial), checked(Width * spatial)];
        }
    }

    public Tensor Decode(Tensor latents)
    {
        using var scope = NewDisposeScope();
        if (!latents.shape.AsSpan().SequenceEqual(DecoderInput))
            throw new InvalidDataException("Incompatible input to the video decoder.");
        int blocks = checked(_vae.DimMult.Length + 2);
        int end = DecoderBlocks == 1 ? blocks : Math.Min(blocks, stage.End - DenoiseBlock - 1);
        using var weights = stage.Weights.Component("vae", stage.MultiBlockStage);
        var state = latents.alias();
        for (int i = FirstDecoder; i < end; i++)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var view = stage.MultiBlockStage ? weights.Section(name => VideoDecoder.BlockOf(name, blocks) == i) : null;
            var decoder = new WanAutoencoder(view ?? weights, _vae, stage.Cancellation, stage.Limits.PrefillChunkTokens);
            var result = decoder.DecodeBlock(state, i);
            state.Dispose();
            state = result;
        }
        return state.MoveToOuterDisposeScope();
    }
}
