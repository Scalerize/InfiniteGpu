using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines.Runtime;

namespace InfiniteGPU.Pipelines.Diffusion;

internal sealed partial class CogVideoModel
{
    public PipelineGuidance Profile()
    {
        if (_dit.InChannels != _vae.LatentChannels || _dit.OutChannels != _vae.LatentChannels ||
            size.Height % Scale != 0 || size.Width % Scale != 0 || (size.Frames - 1) % JointVideo.TemporalScale != 0 ||
            stage.Task != "text-to-video")
            throw new InvalidDataException("Invalid joint guidance grid.");
        var geometry = new GuidanceGeometry(_dit.MaxTextSeqLength, true);
        return geometry.ForBlock(DenoiseBlock, DenoiseBlock, stage.Start, null, stage.Limits.DiffusionSteps,
            _vae.LatentChannels, Frames, Height, Width, false, TextLength, _dit.TextEmbedDim,
            stage.Limits.DiffusionGuidance, new PipelineRuntimeLimits().DiffusionGuidance)
            ?? throw new InvalidDataException("No guided predictions in the assigned phase.");
    }

    public void ServeNegative(GuidanceExchange exchange)
    {
        var schedule = Configuration.Read<VideoDdimSettings>(stage.Model, "scheduler_config.json");
        var solver = new VideoDdim(schedule, stage.Limits.DiffusionSteps);
        using var weights = stage.DenoiserWeights();
        var transformer = new JointVideoTransformer(weights, _dit, stage.Limits.PrefillChunkTokens, stage.Cancellation);
        exchange.Serve(solver.Tick, transformer.Predict);
    }
}
