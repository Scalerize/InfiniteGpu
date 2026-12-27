using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Text;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

internal sealed partial class CogVideoModel(StageContext stage, RenderSize size) : IDiffusionModel, IProjectedPrompts, IGuidedDenoiser
{
    private readonly SpatialDecoderSettings _vae = Configuration.Read<SpatialDecoderSettings>(stage.Model, "vae.config.json");
    private readonly JointAttentionSettings _dit = Configuration.Read<JointAttentionSettings>(stage.Model, "transformer.config.json");
    private readonly T5Configuration _text = Configuration.Read<T5Configuration>(stage.Model, "text_encoder.config.json");
    private int Scale => _vae.BlockOutChannels.Length is >= 3 and <= 12 ? 1 << (_vae.BlockOutChannels.Length - 1) :
        throw new InvalidDataException("Invalid decoder resolution count.");
    private int Frames => (size.Frames - 1) / JointVideo.TemporalScale + 1;
    private int Height => size.Height / Scale;
    private int Width => size.Width / Scale;
    private int TextLength => Math.Min(stage.Limits.DiffusionTextLength, _dit.MaxTextSeqLength);
    public int DenoiseBlock => checked(_text.NumLayers + 1);

    public Tensor[] Condition() => Condition(null);

    public Tensor[] Condition(PromptProjection? projection) =>
        new DiffusionPrompts(stage, _text, TextLength, _dit.TextEmbedDim, DenoiseBlock, Truncate: true, PadTokens: true,
            Projection: projection)
            .Encode(() => (stage.Parameters.Inputs.ContainsKey("prompt") ? stage.Text("prompt") : "", ""));

    public Tensor[] Resume(ActivationStream input, bool predict) => predict
        ? input.ReadBounded(ActivationLimit.Floats(3, 2L * TextLength, _dit.TextEmbedDim))
        : input.ReadBounded(ActivationLimit.Floats(5, checked((long)Frames * Height * Width), _vae.LatentChannels));

    public Tensor Denoise(Tensor[] conditioning, Generator generator)
    {
        using var scope = NewDisposeScope();
        if (conditioning.Length != 1 || conditioning[0].dtype != ScalarType.Float32 ||
            !conditioning[0].shape.AsSpan().SequenceEqual([2L, TextLength, _dit.TextEmbedDim]) ||
            _dit.InChannels != _vae.LatentChannels || _dit.OutChannels != _vae.LatentChannels ||
            size.Height % Scale != 0 || size.Width % Scale != 0 || (size.Frames - 1) % JointVideo.TemporalScale != 0)
            throw new InvalidDataException("Mismatched joint attention context or latent geometry.");
        var schedule = Configuration.Read<VideoDdimSettings>(stage.Model, "scheduler_config.json");
        var solver = new VideoDdim(schedule, stage.Limits.DiffusionSteps);
        double guidance = stage.Limits.DiffusionGuidance;
        var prompt = stage.Guidance?.Prompt(conditioning[0]) ??
            (guidance > 1 ? conditioning[0] : conditioning[0].narrow(0, 1, 1));
        var noise = randn(new long[] { 1, Frames, _vae.LatentChannels, Height, Width }, generator: generator);
        using var weights = stage.DenoiserWeights();
        var transformer = new JointVideoTransformer(weights, _dit, stage.Limits.PrefillChunkTokens, stage.Cancellation);
        var result = solver.Solve(noise, (current, time) =>
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            if (stage.Guidance is { } pair)
                return pair.Predict(current, time, () => transformer.Predict(current, time, prompt));
            var prediction = transformer.Predict(current, time, prompt);
            if (guidance <= 1) return prediction;
            var negative = prediction.narrow(0, 0, 1);
            return GuidanceExchange.Combine(prediction.narrow(0, 1, 1), negative, guidance);
        });
        return result.transpose(1, 2).contiguous().MoveToOuterDisposeScope();
    }

    public Tensor Decode(Tensor latents)
    {
        if (latents.dtype != ScalarType.Float32 ||
            !latents.shape.AsSpan().SequenceEqual([1L, _vae.LatentChannels, Frames, Height, Width]))
            throw new InvalidDataException("Unexpected causal decoder input.");
        using var weights = stage.Weights.Component("vae", stage.MultiBlockStage);
        using var decoder = new SpatialVideoDecoder(weights, _vae, stage.Cancellation);
        return decoder.Decode(latents, size);
    }
}
