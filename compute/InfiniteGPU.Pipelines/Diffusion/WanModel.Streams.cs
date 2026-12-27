using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

internal sealed partial class WanModel
{
    // Default auxiliary condition from UnityVideo (MIT, Licenses/UnityVideo.txt).
    private const string DepthPrompt = "depth map visualization, scene depth from camera, near in warm colors and far in cool colors.";

    private Tensor Paired(WanTransformer transformer, FlowSolver solver, Tensor contexts, Generator generator)
    {
        using var scope = NewDisposeScope();
        Tensor Noise() => randn(new long[] { 1, Vae.ZDim, Frames, Height, Width }, generator: generator);
        // The text encoder emits [auxiliary, prompt]. The transformer consumes
        // [RGB, auxiliary] with independent heads and a shared Euler clock.
        var text = transformer.Prompt(contexts.flip([0]));
        var both = solver.UniformEuler(cat([Noise(), Noise()]), (sample, time) =>
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            return transformer.Predict(sample, time, text, false);
        });
        return both.narrow(0, 0, 1).MoveToOuterDisposeScope();
    }

    private Tensor Causal(WanTransformer transformer, VideoStreams settings, Tensor contexts, Generator generator)
    {
        using var scope = NewDisposeScope();
        int block = settings.BlockFrames, steps = stage.Limits.DiffusionSteps;
        if (block is < 1 or > 16 || settings.HistoryFrames != block || steps <= 0)
            throw new InvalidDataException("Invalid causal video schedule.");
        int padded = checked((Frames + block - 1) / block * block);
        var text = transformer.Prompt(contexts.narrow(0, 1, 1));
        Tensor Noise(int frames) => randn(new long[] { 1, frames, Vae.ZDim, Height, Width }, generator: generator)
            .transpose(1, 2);
        var trajectory = Noise(padded);
        var levels = CausalLevels(steps);
        for (int first = 0; first < padded; first += block)
        {
            using var batch = NewDisposeScope();
            var target = trajectory.narrow(2, first, block);
            var current = target.alias();
            // The fixed first-frame option keeps one anchor and the most recent
            // block-1 frames. Context positions restart at zero for every block.
            var history = first == 0 ? null : block == 1 ? trajectory.narrow(2, 0, 1) :
                cat([trajectory.narrow(2, 0, 1), trajectory.narrow(2, first - block + 1, block - 1)], 2);
            for (int i = 0; i < steps; i++)
            {
                stage.Cancellation.ThrowIfCancellationRequested();
                using var iteration = NewDisposeScope();
                var input = history is null ? current : cat([history, current], 2);
                var estimate = transformer.Predict(input, levels[i].Time, text, false, history is null ? 0 : block);
                var flow = estimate.narrow(2, history is null ? 0 : block, block);
                var clean = (current.to_type(ScalarType.Float64) - flow.to_type(ScalarType.Float64) * levels[i].Sigma)
                    .to_type(ScalarType.Float32);
                if (i == steps - 1) target.copy_(clean);
                else
                {
                    float next = levels[i + 1].Sigma;
                    current.Dispose();
                    current = ((1 - next) * clean + next * Noise(block)).MoveToOuterDisposeScope();
                }
            }
        }
        return trajectory.narrow(2, 0, Frames).contiguous().MoveToOuterDisposeScope();
    }

    // Distilled block schedules look up nearest training sigmas. A final step
    // requested at t=0 uses the last trained sigma, not an untrained zero-noise row.
    private static (float Time, float Sigma)[] CausalLevels(int steps)
    {
        using var scope = NewDisposeScope();
        const int training = 1000;
        var grid = linspace(1, 0, training + 1, dtype: ScalarType.Float32);
        var sigma = Neural.Floats(5 * grid / (1 + 4 * grid));
        var indices = Neural.Floats(linspace(training, 0, steps, dtype: ScalarType.Float32));
        return indices.Select(n =>
        {
            int i = training - (int)n;
            return (training * sigma[i], sigma[Math.Min(i, training - 1)]);
        }).ToArray();
    }
}
