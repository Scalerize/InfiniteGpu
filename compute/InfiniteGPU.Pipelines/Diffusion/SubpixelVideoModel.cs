using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

internal abstract class SubpixelVideoModel : CoupledVideoModel
{
    protected LtxVideoSettings Codec { get; }

    protected SubpixelVideoModel(StageContext stage, RenderSize size)
        : this(stage, size, Configuration.Read<LtxVideoSettings>(stage.Model, "vae.config.json")) { }

    private SubpixelVideoModel(StageContext stage, RenderSize size, LtxVideoSettings codec)
        : base(stage, size, codec.SpatialCompressionRatio, Compressed(size, codec), codec.LatentChannels) =>
        Codec = codec;

    private static int Compressed(RenderSize size, LtxVideoSettings codec)
    {
        if (codec.TemporalCompressionRatio <= 0 || (size.Frames - 1) % codec.TemporalCompressionRatio != 0)
            throw new InvalidDataException("Invalid temporal compression for the video decoder.");
        return (size.Frames - 1) / codec.TemporalCompressionRatio + 1;
    }

    protected override Tensor Decode(Tensor latents, ModelWeights weights) =>
        new LtxVideoDecoder(weights, Codec, Stage.Limits.PrefillChunkTokens, Stage.Cancellation).Decode(latents);
}
