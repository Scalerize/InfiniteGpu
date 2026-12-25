using System.Text.Json.Serialization;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Text;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

internal sealed record WanTransformerConfig
{
    public int[] PatchSize { get; init; } = [1, 2, 2];
    public int AttentionHeadDim { get; init; }
    public int NumAttentionHeads { get; init; }
    public int NumLayers { get; init; }
    public int FreqDim { get; init; } = 256;
    public int InChannels { get; init; }
    public int? OutChannels { get; init; }
    public int TextDim { get; init; }
    public double Eps { get; init; } = 1e-6;
}

internal sealed record WanAutoencoderConfig
{
    public int ZDim { get; init; }
    public int[] DimMult { get; init; } = [1, 2, 4, 4];
    public bool[]? TemperalDownsample { get; init; }
    public int NumResBlocks { get; init; } = 2;
    public int? PatchSize { get; init; }
    public int ScaleFactorSpatial { get; init; } = 8;
    public int ScaleFactorTemporal { get; init; } = 4;
    public bool IsResidual { get; init; }
    public required float[] LatentsMean { get; init; }
    public required float[] LatentsStd { get; init; }
}

internal sealed record FlowSettings
{
    [JsonPropertyName("_class_name")] public string Scheduler { get; init; } = "UniPCMultistepScheduler";
    public int NumTrainTimesteps { get; init; } = 1000;
    public double FlowShift { get; init; } = 1;
    public double Shift { get; init; } = 1;
    public int SolverOrder { get; init; } = 2;
    public string PredictionType { get; init; } = "flow_prediction";
}

internal sealed partial class WanModel(StageContext stage, RenderSize size) : IDiffusionModel
{
    private readonly WanAutoencoderConfig _vae = Configuration.Read<WanAutoencoderConfig>(stage.Model, "vae.config.json");
    private readonly WanTransformerConfig _dit = Configuration.Read<WanTransformerConfig>(stage.Model, "transformer.config.json");
    private readonly T5Configuration? _text = File.Exists(Path.Combine(stage.Model, "text_encoder.config.json"))
        ? Configuration.Read<T5Configuration>(stage.Model, "text_encoder.config.json") : null;
    private int Frames => (size.Frames - 1) / _vae.ScaleFactorTemporal + 1;
    private int Height => size.Height / _vae.ScaleFactorSpatial;
    private int Width => size.Width / _vae.ScaleFactorSpatial;

    public Tensor Denoise(Tensor[] conditioning, Generator generator)
    {
        using var scope = NewDisposeScope();
        using var weights = stage.Weights.Component("transformer", stage.MultiBlockStage);
        var scheduler = Configuration.Read<FlowSettings>(stage.Model, "scheduler_config.json");
        bool image = conditioning.Length == 2;
        if (_dit.InChannels != _vae.ZDim || (_dit.OutChannels ?? _dit.InChannels) != _vae.ZDim ||
            size.Width % _vae.ScaleFactorSpatial != 0 || size.Height % _vae.ScaleFactorSpatial != 0 ||
            (size.Frames - 1) % _vae.ScaleFactorTemporal != 0 ||
            !conditioning[0].shape.SequenceEqual([2L, stage.Limits.DiffusionTextLength, _dit.TextDim]) ||
            image && !conditioning[1].shape.SequenceEqual([1L, _vae.ZDim, 1, Height, Width]))
            throw new InvalidDataException("Mismatched Wan conditioning or latent dimensions.");
        var denoiser = new WanTransformer(weights, _dit, stage.Cancellation, stage.Limits.PrefillChunkTokens);
        var text = denoiser.Prompt(conditioning[0]);
        var noise = randn(new long[] { 1, _vae.ZDim, Frames, Height, Width }, generator: generator);
        var solver = new FlowSolver(scheduler, stage.Limits.DiffusionSteps);
        double guidance = stage.Limits.DiffusionGuidance;
        var result = solver.Solve(noise, (latent, time) =>
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var prediction = NewDisposeScope();
            if (image) latent.narrow(2, 0, 1).copy_(conditioning[1]);
            if (guidance == 1) return denoiser.Predict(latent, time, text.narrow(0, 1, 1), image).MoveToOuterDisposeScope();
            var velocity = denoiser.Predict(latent, time, text, image);
            var unconditioned = velocity.narrow(0, 0, 1);
            return (unconditioned + (velocity.narrow(0, 1, 1) - unconditioned) * guidance).MoveToOuterDisposeScope();
        });
        if (image) result.narrow(2, 0, 1).copy_(conditioning[1]);
        return result.MoveToOuterDisposeScope();
    }

}
