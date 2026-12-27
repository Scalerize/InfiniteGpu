using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Vision;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

/// <summary>The same latent encoder and independently assignable resolution
/// levels serve masked input channels and timestep-based image conditioning.</summary>
internal sealed class WanVideoCodec(StageContext stage, RenderSize size)
{
    internal WanAutoencoderConfig Config { get; } = Configuration.Read<WanAutoencoderConfig>(stage.Model, "vae.config.json");
    internal int Frames => (size.Frames - 1) / Config.ScaleFactorTemporal + 1;
    internal int Height => size.Height / Config.ScaleFactorSpatial;
    internal int Width => size.Width / Config.ScaleFactorSpatial;
    internal int Blocks => checked(Config.DimMult.Length + 2);
    internal long[] Latent(int frames) => [1, Config.ZDim, frames, Height, Width];
    internal ActivationLimit ReferenceLimit => ActivationLimit.Floats(5, checked((long)Height * Width), Config.ZDim);

    internal Tensor EncodeReference(bool fill, bool roundCrop = false)
    {
        using var scope = NewDisposeScope();
        var settings = fill ? new ImageSettings
        {
            Resample = 1, DoCenterCrop = true, ResizeToFill = true, RoundCenter = roundCrop
        } : new ImageSettings();
        var frame = new ImageProcessor(stage, settings).Load(size.Width, targetHeight: size.Height);
        using var autoencoder = stage.Weights.Component("vae", stage.MultiBlockStage);
        int patch = Config.PatchSize ?? 1;
        var shape = autoencoder.Describe("encoder.conv_in.weight").Dimensions;
        int channels = checked((int)Math.Max(shape[0], shape[1]));
        int rows = VolumeSlab.ConditioningTile(size.Height / patch, size.Width / patch, channels,
            (long)Height * Width, stage.Limits.PrefillChunkTokens);
        return new WanAutoencoder(autoencoder, Config, stage.Cancellation, rows)
            .Encode(frame.unsqueeze(2)).MoveToOuterDisposeScope();
    }

    internal Tensor[] Resume(ActivationStream input, int denoise)
    {
        var shape = DecoderInput(denoise);
        return input.ReadBounded(ActivationLimit.Floats(5, checked(shape[2] * shape[3] * shape[4]), shape[1]));
    }

    private int FirstDecoder(int denoise) => Math.Max(0, stage.Start - denoise - 1);

    private long[] DecoderInput(int denoise)
    {
        if (FirstDecoder(denoise) == 0) return Latent(Frames);
        int levels = Config.DimMult.Length;
        int index = FirstDecoder(denoise) - 1;
        if (levels < 1 || index > levels) throw new InvalidDataException("Invalid decoder resolution.");
        string name = index == levels ? "vae.decoder.conv_out.weight" :
            $"vae.decoder.up_blocks.{index}.resnets.0.conv1.weight";
        var kernel = stage.Weights.Describe(name).Dimensions;
        if (kernel.Length != 5 || kernel[1] < 1) throw new InvalidDataException("Incompatible volume input.");
        int spatial = 1;
        for (int i = 0; i < Math.Min(index, levels - 1); i++) spatial = checked(spatial * 2);
        int temporal = VideoDecoder.TemporalScale(Config.ScaleFactorTemporal, index, Config.TemperalDownsample);
        return [1, kernel[1], checked((Frames - 1L) * temporal + 1), checked(Height * spatial), checked(Width * spatial)];
    }

    internal Tensor Decode(Tensor latents, int denoise, int decoderBlocks)
    {
        using var scope = NewDisposeScope();
        if (!latents.shape.AsSpan().SequenceEqual(DecoderInput(denoise)))
            throw new InvalidDataException("Incompatible input to the video decoder.");
        int blocks = Blocks;
        int end = decoderBlocks == 1 ? blocks : Math.Min(blocks, stage.End - denoise - 1);
        using var weights = stage.Weights.Component("vae", stage.MultiBlockStage);
        var state = latents.alias();
        for (int i = FirstDecoder(denoise); i < end; i++)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var view = stage.MultiBlockStage ? weights.Section(name => VideoDecoder.BlockOf(name, blocks) == i) : null;
            var decoder = new WanAutoencoder(view ?? weights, Config, stage.Cancellation, stage.Limits.PrefillChunkTokens);
            var result = decoder.DecodeBlock(state, i);
            state.Dispose();
            state = result;
        }
        return state.MoveToOuterDisposeScope();
    }
}
