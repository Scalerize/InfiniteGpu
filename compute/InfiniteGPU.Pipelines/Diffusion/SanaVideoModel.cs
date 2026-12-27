using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

internal sealed class SanaVideoModel(StageContext stage, RenderSize size) : SubpixelVideoModel(stage, size)
{
    private readonly AudioVideoTransformer _dit =
        Configuration.Read<AudioVideoTransformer>(stage.Model, "transformer.config.json");
    private readonly LayeredVideoPrompts _prompts = new(stage,
        Configuration.Read<CausalPromptSettings>(stage.Model, "text_encoder.config.json"));

    public override int DenoiseBlock => checked(_prompts.Layers + 1);
    public override Tensor[] Condition() => _prompts.Encode();
    protected override Tensor[] Read(ActivationStream input) => _prompts.Read(input, _prompts.Layers);

    internal override LatentStreams DenoiseBoth(Tensor[] conditioning, Generator generator)
    {
        using var scope = NewDisposeScope();
        _prompts.Validate(conditioning, _prompts.Layers);
        var schedule = Configuration.Read<AudioVideoSchedule>(Stage.Model, "scheduler_config.json");
        var sampler = new AudioVideoSampler(schedule, Stage.Limits.DiffusionSteps,
            (float)Stage.Limits.DiffusionGuidance, Stage.Cancellation);
        int fps = Stage.Limits.DiffusionFramesPerSecond;
        int samples = AudioVideoTransformer.AudioTokens(Size.Frames, fps);
        ulong seed = unchecked((ulong)generator.initial_seed());
        using var sound = new Generator(unchecked(seed + 0x9E3779B97F4A7C15UL), CPU);
        using var refresh = new Generator(unchecked(seed + 7919UL), CPU);
        var noise = new LatentStreams(randn(LatentShape, generator: generator),
            randn([1, samples, _dit.AudioChannels], generator: sound));
        using var weights = Stage.DenoiserWeights();
        var model = new CoupledDenoiser(weights, _dit, Stage.Limits.PrefillChunkTokens, Stage.Cancellation);
        var positions = model.Prepare(Frames, Height, Width, Codec.TemporalCompressionRatio, fps, samples);
        var contexts = conditioning.Select(model.Context).ToArray();
        return sampler.Run(noise, refresh, (current, video, audio, branch) =>
            model.Predict(current, video, audio, contexts[branch], positions)).Move();
    }
}
