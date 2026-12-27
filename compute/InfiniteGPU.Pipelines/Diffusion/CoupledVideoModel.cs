using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

/// <summary>One prediction pass updates both streams. The silent video contract
/// sends only the bounded visual readout to the decoder worker.</summary>
internal abstract class CoupledVideoModel : IDiffusionModel
{
    protected StageContext Stage { get; }
    protected RenderSize Size { get; }
    protected int Frames { get; }
    protected int Height { get; }
    protected int Width { get; }
    private readonly int _channels;
    protected long[] LatentShape => [1, _channels, Frames, Height, Width];
    protected virtual long[] ReadoutShape => LatentShape;

    protected CoupledVideoModel(StageContext stage, RenderSize size, int spatial, int frames, int channels)
    {
        Stage = stage;
        Size = size;
        if (spatial <= 0 || frames < 1 || channels < 1 || size.Height % spatial != 0 ||
            size.Width % spatial != 0 || stage.Limits.PrefillChunkTokens < 1)
            throw new InvalidDataException("Mismatched paired audio/video geometry.");
        Frames = frames;
        Height = size.Height / spatial;
        Width = size.Width / spatial;
        _channels = channels;
    }

    public abstract int DenoiseBlock { get; }
    public abstract Tensor[] Condition();
    protected abstract Tensor[] Read(ActivationStream input);
    internal abstract LatentStreams DenoiseBoth(Tensor[] conditioning, Generator generator);
    protected abstract Tensor Decode(Tensor latents, ModelWeights weights);

    public Tensor[] Resume(ActivationStream input, bool predict)
    {
        if (predict) return Read(input);
        var shape = ReadoutShape;
        return input.ReadBounded(ActivationLimit.Floats(5, checked(shape[2] * shape[3] * shape[4]), shape[1]));
    }

    public virtual Tensor Denoise(Tensor[] conditioning, Generator generator)
    {
        var streams = DenoiseBoth(conditioning, generator);
        streams.Audio.Dispose();
        return streams.Video;
    }

    public Tensor Decode(Tensor latents)
    {
        if (latents.dtype != ScalarType.Float32 || !latents.shape.AsSpan().SequenceEqual(ReadoutShape))
            throw new InvalidDataException("Unexpected latent volume for the video decoder.");
        using var weights = Stage.Weights.Component("vae", Stage.MultiBlockStage);
        return Decode(latents, weights);
    }
}
