using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

/// <summary>Parallel Decoding Distillation. Integrate a block by combining its output
/// weights before the projection, without materializing a video per fine interval.
/// The base clock and integration coefficients use double precision.</summary>
internal sealed class ParallelSampler
{
    internal readonly record struct Step(int First, float Timestep, float Scale, float[] Weights);
    private readonly ParallelSchedule _config;
    private readonly CancellationToken _ct;

    internal ParallelSampler(ParallelSchedule config, int heads, CancellationToken ct)
    {
        config.Validate(heads);
        _config = config;
        _ct = ct;
    }

    private Step Interval(int i)
    {
        double maximum = _config.GridMaxT;
        double shift = _config.VideoSchedulerShift;
        double Clock(int index) => maximum * (_config.PddSteps - index) / _config.PddSteps;
        double Denominator(double clock) => maximum + (shift - 1) * clock;
        int first = _config.PddStepIndices[i], last = _config.PddStepIndices[i + 1];
        double start = Clock(first);
        float time = (float)(1000 * (shift * start * maximum / Denominator(start)));
        var weights = new double[last - first];
        for (int j = first; j < last; j++)
        {
            double left = Clock(j), right = Clock(j + 1);
            weights[j - first] = shift * maximum * maximum * (right - left) / (Denominator(left) * Denominator(right));
        }
        double total = weights.Sum();
        if (!double.IsFinite(total) || total >= 0 || !float.IsFinite(time))
            throw new InvalidDataException("Invalid prediction interval.");
        return new(first, time, (float)total, weights.Select(w => (float)(w / total)).ToArray());
    }

    internal Tensor Run(Tensor noise, Func<Tensor, Step, Tensor> prediction)
    {
        using var scope = NewDisposeScope();
        var state = noise.mul((float)_config.GridMaxT);
        for (int i = 0; i < _config.NumInferenceSteps; ++i)
        {
            _ct.ThrowIfCancellationRequested();
            using var iteration = NewDisposeScope();
            var step = Interval(i);
            state.add_(prediction(state, step).mul_(step.Scale));
        }
        return state.MoveToOuterDisposeScope();
    }

    internal static Tensor Project(ModelWeights weights, Tensor state, int rows, Step step) =>
        weights.ProjectMixture(state, "proj_out", checked(rows * step.First), rows, step.Weights);
}
