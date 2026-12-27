using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

internal sealed class ParallelVideoModel : IDiffusionModel
{
    private readonly StageContext _stage;
    private readonly WanVideoCodec _codec;
    private readonly RecurrentVideoPrompts _prompts;
    private readonly ParallelVideoSettings _dit;

    internal ParallelVideoModel(StageContext stage, RenderSize size)
    {
        _stage = stage;
        _codec = new(stage, size);
        _prompts = new(stage, Configuration.Read<DecoderConfig>(stage.Model, "text_encoder.config.json"), _codec);
        _dit = Configuration.Read<ParallelVideoSettings>(stage.Model, "transformer.config.json");
        var vae = _codec.Config;
        if (stage.Limits.PrefillChunkTokens < 1 || _dit.PatchSize is not [1, > 0, > 0] ||
            vae.ScaleFactorSpatial <= 0 || vae.ScaleFactorTemporal <= 0 || _dit.TextEmbedDim <= 0 ||
            _dit.InChannels != 2L * vae.ZDim + 1 || _dit.OutChannels != vae.ZDim ||
            size.Height % checked(vae.ScaleFactorSpatial * _dit.PatchSize[1]) != 0 ||
            size.Width % checked(vae.ScaleFactorSpatial * _dit.PatchSize[2]) != 0 ||
            (size.Frames - 1) % vae.ScaleFactorTemporal != 0)
            throw new InvalidDataException("Mismatched parallel video dimensions.");
    }

    public int DenoiseBlock => checked(_prompts.Layers + 1);
    public int DecoderBlocks => _codec.Blocks;
    public Tensor[] Condition() => _prompts.Encode();
    public Tensor[] Resume(ActivationStream input, bool predict) => predict ? _prompts.Read(input, final: true) :
        _codec.Resume(input, DenoiseBlock);
    public Tensor Decode(Tensor latents) => _codec.Decode(latents, DenoiseBlock, DecoderBlocks);

    public Tensor Denoise(Tensor[] conditioning, Generator generator)
    {
        using var scope = NewDisposeScope();
        _prompts.Validate(conditioning, final: true);
        var config = Configuration.Read<ParallelSchedule>(_stage.Model, "scheduler_config.json");
        var sampler = new ParallelSampler(config, _dit.PddSteps, _stage.Cancellation);
        var routing = new SparseVideoAttention(_codec.Frames, _codec.Height / _dit.PatchSize[1],
            _codec.Width / _dit.PatchSize[2], checked((int)conditioning[0].size(1)),
            config.VsaTilePolicy[0] == "first", config.VsaSparsity);
        var noise = randn(_codec.Latent(_codec.Frames), generator: generator);
        var condition = zeros([1, _dit.OutChannels + 1, _codec.Frames, _codec.Height, _codec.Width], dtype: ScalarType.Float32);
        if (conditioning.Length == 2)
        {
            var first = condition.narrow(2, 0, 1);
            first.narrow(1, 0, _dit.OutChannels).copy_(conditioning[1]);
            first.narrow(1, _dit.OutChannels, 1).fill_(1);
        }
        using var weights = _stage.DenoiserWeights();
        var model = new ParallelVideoTransformer(weights, _dit, _stage.Limits.PrefillChunkTokens, _stage.Cancellation);
        var context = model.Prepare(conditioning[0]);
        return sampler.Run(noise, (state, step) => model.Predict(state, condition, context, step, routing))
            .MoveToOuterDisposeScope();
    }
}
