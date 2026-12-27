using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Text;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

internal interface IDualStreamPrompts
{
    int Layers { get; }
    Tensor[] Encode();
    Tensor[] Read(ActivationStream input, bool complete);
    void Validate(Tensor[] state, bool complete);
}

internal sealed class HunyuanVideoModel(StageContext stage, RenderSize size, bool glyph = false) : IDiffusionModel
{
    private readonly CausalVideoSettings _vae = Configuration.Read<CausalVideoSettings>(stage.Model, "vae.config.json");
    private readonly DualStreamSettings _dit = Configuration.Read<DualStreamSettings>(stage.Model, "transformer.config.json");
    private readonly IDualStreamPrompts _prompts = CreatePrompts(stage, glyph);

    private static IDualStreamPrompts CreatePrompts(StageContext stage, bool glyph)
    {
        using var description = Configuration.Read<System.Text.Json.JsonDocument>(stage.Model, "text_encoder.config.json");
        var config = glyph ? CausalPromptSettings.VisualLanguage(description.RootElement, "qwen2_5_vl_text")
            : Configuration.ReadOrDefault<CausalPromptSettings>(description.RootElement);
        const string secondary = "text_encoder_2.config.json";
        return glyph ? new GlyphVideoPrompts(stage, config, Configuration.Read<T5Configuration>(stage.Model, secondary))
            : new CausalVideoPrompts(stage, config, Configuration.Read<PooledPromptSettings>(stage.Model, secondary));
    }
    private int Frames => (size.Frames - 1) / DualStreamVideo.TemporalScale + 1;
    private int Height => size.Height / _vae.SpatialCompressionRatio;
    private int Width => size.Width / _vae.SpatialCompressionRatio;
    private long[] LatentShape => [1, _vae.LatentChannels, Frames, Height, Width];
    public int DenoiseBlock => checked(_prompts.Layers + 1);

    public Tensor[] Condition() => _prompts.Encode();

    public Tensor[] Resume(ActivationStream input, bool predict) => predict ? _prompts.Read(input, complete: true) :
        input.ReadBounded(ActivationLimit.Floats(5, checked((long)Frames * Height * Width), _vae.LatentChannels));

    public Tensor Denoise(Tensor[] conditioning, Generator generator)
    {
        using var scope = NewDisposeScope();
        _prompts.Validate(conditioning, complete: true);
        if (_dit.Glyph != glyph || _dit.InChannels != (glyph ? 2L * _vae.LatentChannels + 1 : _vae.LatentChannels) ||
            _dit.OutChannels != _vae.LatentChannels ||
            size.Height % _vae.SpatialCompressionRatio != 0 || size.Width % _vae.SpatialCompressionRatio != 0 ||
            (size.Frames - 1) % DualStreamVideo.TemporalScale != 0)
            throw new InvalidDataException("Mismatched dual-stream latent geometry.");
        var schedule = Configuration.Read<FlowSettings>(stage.Model, "scheduler_config.json");
        var solver = new FlowSolver(schedule, stage.Limits.DiffusionSteps);
        var noise = randn(LatentShape, generator: generator);
        using var weights = stage.DenoiserWeights(reversed: _dit.NativeShiftFirst ? "norm_out.linear" : null);
        var transformer = new DualStreamTransformer(weights, _dit, stage.Limits.PrefillChunkTokens, stage.Cancellation);
        return solver.UniformEuler(noise, (current, time) =>
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var branch = NewDisposeScope();
            float strength = (float)stage.Limits.DiffusionGuidance;
            var positive = transformer.Predict(current, time, conditioning[0], conditioning[1], strength);
            if (!glyph || strength == 1) return positive.MoveToOuterDisposeScope();
            var negative = transformer.Predict(current, time, conditioning[2], conditioning[3], 0, branch: 1);
            return positive.sub_(negative).mul_(strength).add_(negative).MoveToOuterDisposeScope();
        }).MoveToOuterDisposeScope();
    }

    public Tensor Decode(Tensor latents)
    {
        if (latents.dtype != ScalarType.Float32 || !latents.shape.AsSpan().SequenceEqual(LatentShape))
            throw new InvalidDataException("Unexpected causal decoder input.");
        using var weights = stage.Weights.Component("vae", stage.MultiBlockStage);
        return new CausalVideoDecoder(weights, _vae, stage.Limits.PrefillChunkTokens, stage.Cancellation).Decode(latents);
    }
}
