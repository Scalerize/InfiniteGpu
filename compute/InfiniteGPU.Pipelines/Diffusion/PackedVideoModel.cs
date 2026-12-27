using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Text;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

internal sealed class PackedVideoModel : CoupledVideoModel
{
    private readonly PackedGeometry _geometry;
    private readonly CausalPromptSettings _prompt;
    private readonly PatchDecoderSettings _decoder;
    protected override long[] ReadoutShape => _decoder.DirectPixels
        ? [1, _geometry.Width, Frames, Height / PackedGeometry.Patch, Width / PackedGeometry.Patch]
        : LatentShape;
    private int Length => Math.Min(PackedGeometry.MaximumPrompt, Stage.Limits.DiffusionTextLength);
    public override int DenoiseBlock => PackedGeometry.Readout + 1;

    internal PackedVideoModel(StageContext stage, RenderSize size)
        : this(stage, size, Configuration.Read<PackedGeometry>(stage.Model, "transformer.config.json")) { }

    private PackedVideoModel(StageContext stage, RenderSize size, PackedGeometry model)
        : base(stage, size, PatchDecoder.Spatial, PatchDecoder.LatentFrames(size.Frames), model.Channels)
    {
        _geometry = model;
        _prompt = Configuration.Read<CausalPromptSettings>(stage.Model, "text_encoder.config.json");
        _decoder = Configuration.Read<PatchDecoderSettings>(stage.Model, "vae.config.json");
        if (Height % PackedGeometry.Patch != 0 || Width % PackedGeometry.Patch != 0 ||
            _prompt.NumHiddenLayers <= PackedGeometry.Readout)
            throw new InvalidDataException("Unexpected packed video geometry or prompt depth.");
    }

    private Tensor Check(Tensor[] values)
    {
        if (values is not [var tensor] || tensor.dtype != ScalarType.Float32 ||
            tensor.shape is not [1, var length, var width] || width != _prompt.HiddenSize || length < 1 || length > Length)
            throw new InvalidDataException("Unexpected packed language context.");
        return tensor;
    }

    protected override Tensor[] Read(ActivationStream input)
    {
        var context = input.ReadBounded(ActivationLimit.Floats(3, Length, _prompt.HiddenSize));
        Check(context);
        return context;
    }

    public override Tensor[] Condition()
    {
        using var scope = NewDisposeScope();
        using var text = Stage.Weights.Component("text_encoder");
        Tensor state;
        if (Stage.First)
        {
            using var tokenizer = new CheckpointTokenizer(Stage.Model, Stage.Directory);
            using var embedding = text.Section("text_encoder.embed_tokens.");
            var ids = tokenizer.Ids(Stage.Text("prompt"));
            if (ids.Length == 0) throw new InvalidDataException("A packed video request needs a text prompt.");
            state = embedding.Lookup("embed_tokens", ids.Length > Length ? ids[..Length] : ids).unsqueeze(0);
        }
        else
        {
            using var input = new ActivationStream(Stage, false);
            state = Read(input)[0];
            input.ExpectEnd();
        }
        // Capture the intermediate hidden state before the language model's final norm.
        var context = new CausalTextTower(Stage, _prompt, text).Run(state, PackedGeometry.Readout);
        return [context.unsqueeze(0).MoveToOuterDisposeScope()];
    }

    internal override LatentStreams DenoiseBoth(Tensor[] conditioning, Generator generator)
    {
        using var scope = NewDisposeScope();
        var prompt = Check(conditioning);
        using var weights = Stage.DenoiserWeights(directPixels: _decoder.DirectPixels);
        var model = new PackedDenoiser(weights, _geometry, Stage.Limits.PrefillChunkTokens, Stage.Cancellation);
        var schedule = Configuration.Read<PackedSchedule>(Stage.Model, "scheduler_config.json");
        if (schedule.DirectPixels != _decoder.DirectPixels || schedule.DirectPixels && schedule != PackedSchedule.Direct)
            throw new InvalidDataException("Mismatched sampling schedule and visual readout.");
        var video = randn(LatentShape, generator: generator);
        var audio = randn([1, PatchDecoder.AudioRows(Size.Frames), _geometry.AudioChannels], generator: generator);
        return model.Sample(prompt, video, audio, schedule, Stage.Limits.DiffusionSteps).Move();
    }

    protected override Tensor Decode(Tensor latents, ModelWeights weights)
    {
        _ = _decoder.Geometry(_geometry.Channels);
        int tile = Stage.Limits.PrefillChunkTokens;
        return _decoder.DirectPixels
            ? new DirectPixelDecoder(weights, _decoder, tile, Stage.Cancellation).Decode(latents, Size)
            : new PatchVideoDecoder(weights, _decoder, tile, Stage.Cancellation).Decode(latents, Size);
    }
}
