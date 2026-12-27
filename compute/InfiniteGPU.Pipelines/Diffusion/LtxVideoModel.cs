using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

internal sealed partial class LtxVideoModel : SubpixelVideoModel
{
    private readonly LtxGeometry _geometry;
    private readonly GemmaVideoPrompts _prompts;
    public override int DenoiseBlock => checked(_prompts.Layers + 2);

    internal LtxVideoModel(StageContext stage, RenderSize size) : base(stage, size)
    {
        _geometry = Configuration.Read<LtxGeometry>(stage.Model, "transformer.config.json");
        var language = Configuration.Read<PromptTower>(stage.Model, "text_encoder.config.json");
        _prompts = new(stage, language, _geometry);
        if (_geometry.Latents != Codec.LatentChannels || _geometry.AudioChannels % 8 != 0)
            throw new InvalidDataException("Incompatible visual and audio patches.");
    }

    public override Tensor[] Condition() => _prompts.Encode();
    protected override Tensor[] Read(ActivationStream input) => _prompts.Read(input, _prompts.Layers + 1);

    internal override LatentStreams DenoiseBoth(Tensor[] conditioning, Generator generator)
    {
        using var scope = NewDisposeScope();
        _prompts.Check(conditioning);
        using var weights = Stage.DenoiserWeights();
        var limits = Stage.Limits;
        var model = new LtxDenoiser(weights, _geometry, limits.PrefillChunkTokens, Stage.Cancellation);
        if (_geometry.WorldChannels != 0)
            throw new InvalidOperationException("The state-conditioned renderer has no audio branch.");
        var schedule = Configuration.Read<LtxSchedule>(Stage.Model, "scheduler_config.json");
        int rate = limits.DiffusionFramesPerSecond;
        int samples = LtxGeometry.AudioTokens(Size.Frames, rate);
        var grid = model.Prepare(Frames, Height, Width, Codec.TemporalCompressionRatio, Codec.SpatialCompressionRatio,
            rate, samples);
        var video = randn(LatentShape, generator: generator).flatten(2).transpose(1, 2).contiguous();
        var audio = randn([1, 8, samples, _geometry.AudioChannels / 8], generator: generator)
            .transpose(1, 2).flatten(2).contiguous();
        var current = new LatentStreams(video, audio);
        float[] values = schedule.Distilled
            ? LtxSchedule.DistilledSigmas.ToArray()
            : Sigmas(limits.DiffusionSteps, schedule.Dynamic ? LtxSchedule.Shift(video.size(1)) : 2.05);
        for (int i = 0; i + 1 < values.Length; ++i)
        {
            Stage.Cancellation.ThrowIfCancellationRequested();
            using var step = NewDisposeScope();
            float sigma = values[i], delta = values[i + 1] - sigma;
            var velocity = model.Predict(current, conditioning, grid, sigma * 1000);
            Advance(video, velocity.Video);
            Advance(audio, velocity.Audio);

            void Advance(Tensor state, Tensor prediction)
            {
                var denoised = (state - sigma * prediction).chunk(2, 0);
                var estimate = denoised[0];
                if (!schedule.Distilled && limits.DiffusionGuidance > 1)
                    estimate.add_((estimate - denoised[1]) * (limits.DiffusionGuidance - 1));
                state.add_(((state - estimate) / sigma) * delta);
            }
        }
        var result = video.transpose(1, 2).reshape(LatentShape);
        return new LatentStreams(result, audio).Move();
    }

    private static float[] Sigmas(int steps, double mu)
    {
        if (steps < 1 || !double.IsFinite(mu)) throw new InvalidDataException("Invalid flow schedule.");
        if (steps == 1) return [1, 0];
        var values = new float[checked(steps + 1)];
        float shift = (float)Math.Exp(mu);
        for (int i = 0; i < steps; ++i)
        {
            float t = (float)((steps - i) / (double)steps);
            values[i] = shift / (shift + (1f / t - 1f));
        }
        float scale = (1f - values[steps - 1]) / 0.9f;
        if (!float.IsFinite(scale) || scale <= 0) throw new InvalidDataException("A video trajectory is too large.");
        for (int i = 0; i < steps; ++i) values[i] = 1f - (1f - values[i]) / scale;
        return values;
    }
}
