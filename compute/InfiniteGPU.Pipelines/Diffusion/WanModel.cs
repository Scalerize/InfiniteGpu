using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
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
    public int? TextLen { get; init; }
    public bool NativeProcessing { get; init; }
    public VideoStreams? VideoStreams { get; init; }
    public string? DefaultNegativePrompt { get; init; }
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

internal sealed record FlowSettings : FlowSchedule
{
    public int SolverOrder { get; init; } = 2;
    public string PredictionType { get; init; } = "flow_prediction";
}

internal sealed partial class WanModel(StageContext stage, RenderSize size, double? boundary = null,
    DenoisingPlan? assignment = null) : IDiffusionModel, IPhasedDenoiser, IProjectedPrompts, IGuidedDenoiser
{
    private readonly WanVideoCodec _codec = new(stage, size);
    private WanAutoencoderConfig Vae => _codec.Config;
    private readonly WanTransformerConfig _dit = Configuration.Read<WanTransformerConfig>(stage.Model, "transformer.config.json");
    private readonly T5Configuration? _text = File.Exists(Path.Combine(stage.Model, "text_encoder.config.json"))
        ? Configuration.Read<T5Configuration>(stage.Model, "text_encoder.config.json") : null;
    private int Frames => _codec.Frames;
    private int Height => _codec.Height;
    private int Width => _codec.Width;
    private int TextLength => Math.Min(stage.Limits.DiffusionTextLength, _dit.TextLen ?? int.MaxValue);

    public Tensor Denoise(Tensor[] conditioning, Generator generator) => Advance(conditioning, generator, true)[0];

    public Tensor[] DenoisePhase(Tensor[] state, Generator? generator) => Advance(state, generator, stage.Runs(LastDenoiseBlock));

    private FlowSettings Schedule => Configuration.Read<FlowSettings>(stage.Model, "scheduler_config.json");
    private FlowCheckpoint Phase(FlowSolver solver) =>
        solver.Split(boundary ?? throw new InvalidDataException("A second expert needs a noise threshold."));

    private Tensor[] Advance(Tensor[] conditioning, Generator? generator, bool complete)
    {
        using var scope = NewDisposeScope();
        var scheduler = Schedule;
        bool image = stage.Task == "image-to-video";
        int promptCount = image ? 2 : 1;
        if (conditioning.Length < promptCount || generator is not null && conditioning.Length != promptCount ||
            _dit.InChannels != Vae.ZDim || (_dit.OutChannels ?? _dit.InChannels) != Vae.ZDim ||
            size.Width % Vae.ScaleFactorSpatial != 0 || size.Height % Vae.ScaleFactorSpatial != 0 ||
            (size.Frames - 1) % Vae.ScaleFactorTemporal != 0 ||
            !conditioning[0].shape.SequenceEqual([2L, TextLength, _dit.TextDim]) ||
            image && !conditioning[1].shape.SequenceEqual([1L, Vae.ZDim, 1, Height, Width]))
            throw new InvalidDataException("Mismatched Wan conditioning or latent dimensions.");
        var solver = new FlowSolver(scheduler, stage.Limits.DiffusionSteps);
        if (_dit.VideoStreams is { } streams)
        {
            if (boundary != null || image || generator is null || !complete)
                throw new InvalidDataException("A video stream requires one text-conditioned model.");
            using var weights = stage.DenoiserWeights();
            var denoiser = new WanTransformer(weights, _dit, stage.Cancellation, stage.Limits.PrefillChunkTokens);
            var generated = streams.Paired
                ? Paired(denoiser, solver, conditioning[0], generator)
                : Causal(denoiser, streams, conditioning[0], generator);
            return [generated.MoveToOuterDisposeScope()];
        }
        var checkpoint = complete && generator is not null ? null : Phase(solver);
        int start = generator is null ? checkpoint!.Iteration : 0;
        int end = complete ? stage.Limits.DiffusionSteps : checkpoint!.Iteration;
        Tensor[] history = generator is null ? conditioning[promptCount..] :
            [randn(_codec.Latent(Frames), generator: generator)];
        var prompt = stage.Guidance?.Prompt(conditioning[0]) ?? conditioning[0];
        using var experts = new Experts(stage, _dit, boundary * scheduler.NumTrainTimesteps, assignment);
        bool defaults = scheduler.NativeFlow && stage.Limits.DiffusionGuidance == new PipelineRuntimeLimits().DiffusionGuidance;
        var result = solver.Advance(history, start, end, (latent, time) =>
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var prediction = NewDisposeScope();
            var (denoiser, text, low) = experts.Select(time, prompt);
            double guidance = defaults ? (low ? scheduler.LowGuidance : scheduler.HighGuidance)
                ?? stage.Limits.DiffusionGuidance : stage.Limits.DiffusionGuidance;
            if (image) latent.narrow(2, 0, 1).copy_(conditioning[1]);
            if (stage.Guidance is { } pair)
                return pair.Predict(latent, time, () => denoiser.Predict(latent, time, text, image)).MoveToOuterDisposeScope();
            if (guidance == 1) return denoiser.Predict(latent, time, text.narrow(0, 1, 1), image).MoveToOuterDisposeScope();
            var velocity = denoiser.Predict(latent, time, text, image);
            var unconditioned = velocity.narrow(0, 0, 1);
            return GuidanceExchange.Combine(velocity.narrow(0, 1, 1), unconditioned, guidance).MoveToOuterDisposeScope();
        });
        if (!complete) result = checkpoint!.Pack(conditioning.AsSpan(0, promptCount), result);
        else if (image) result[0].narrow(2, 0, 1).copy_(conditioning[1]);
        foreach (var t in result) t.MoveToOuterDisposeScope();
        return result;
    }

    // Both experts integrate the same trajectory, so the solver history crosses the
    // boundary. Weights, projected prompts and attention caches belong to one expert.
    private sealed class Experts(StageContext stage, WanTransformerConfig primary,
        double? threshold, DenoisingPlan? plan) : IDisposable
    {
        private ModelWeights? _weights;
        private WanTransformer? _denoiser;
        private bool _low;

        internal (WanTransformer Denoiser, Tensor Text, bool Low) Select(int timestep, Tensor prompt)
        {
            bool low = timestep < threshold;
            if (_denoiser == null || low != _low)
            {
                _weights?.Dispose();
                var name = low ? "transformer_2" : "transformer";
                var config = low ? Configuration.Read<WanTransformerConfig>(stage.Model, name + ".config.json") : primary;
                _weights = stage.DenoiserWeights(name, sequential: threshold.HasValue, plan: plan);
                _denoiser = new WanTransformer(_weights, config, stage.Cancellation, stage.Limits.PrefillChunkTokens);
                _low = low;
            }
            return (_denoiser, _weights!.Cached("prompt.embeddings", () => _denoiser.Prompt(prompt)), low);
        }

        public void Dispose() => _weights?.Dispose();
    }
}
