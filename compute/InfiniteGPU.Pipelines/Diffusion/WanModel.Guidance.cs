using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines.Runtime;

namespace InfiniteGPU.Pipelines.Diffusion;

internal sealed partial class WanModel
{
    public PipelineGuidance Profile()
    {
        if (_dit.VideoStreams != null || _dit.InChannels != Vae.ZDim ||
            (_dit.OutChannels ?? _dit.InChannels) != Vae.ZDim || size.Width % Vae.ScaleFactorSpatial != 0 ||
            size.Height % Vae.ScaleFactorSpatial != 0 || (size.Frames - 1) % Vae.ScaleFactorTemporal != 0)
            throw new InvalidDataException("This latent schedule cannot split its guidance.");
        return Schedule.Guidance(_dit.TextLen ?? int.MaxValue).ForBlock(DenoiseBlock, LastDenoiseBlock,
            stage.Start, boundary, stage.Limits.DiffusionSteps, Vae.ZDim, Frames, Height, Width,
            stage.Task == "image-to-video", TextLength, _dit.TextDim, stage.Limits.DiffusionGuidance,
            new PipelineRuntimeLimits().DiffusionGuidance)
            ?? throw new InvalidDataException("No guided predictions in the assigned phase.");
    }

    public void ServeNegative(GuidanceExchange exchange)
    {
        var schedule = Schedule;
        var solver = new FlowSolver(schedule, stage.Limits.DiffusionSteps);
        using var experts = new Experts(stage, _dit, boundary * schedule.NumTrainTimesteps, assignment);
        exchange.Serve(solver.Tick, (sample, time, prompt) =>
        {
            var (predictor, text, _) = experts.Select(time, prompt);
            return predictor.Predict(sample, time, text, stage.Task == "image-to-video");
        });
    }
}
