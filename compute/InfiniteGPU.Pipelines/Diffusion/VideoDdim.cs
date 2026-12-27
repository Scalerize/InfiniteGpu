using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

/// <summary>Trailing DDIM with a velocity prediction and an optional zero terminal SNR.
/// Spacing uses rounded timesteps, whereas the previous alpha uses the integer stride.</summary>
internal sealed class VideoDdim
{
    private readonly double[] _alpha;
    private readonly double[] _times;
    private readonly double _final;

    internal VideoDdim(VideoDdimSettings settings, int steps)
    {
        settings.Validate();
        var schedule = new DiffusionNoise
        {
            NumTrainTimesteps = settings.NumTrainTimesteps, BetaSchedule = settings.BetaSchedule,
            BetaStart = settings.BetaStart, BetaEnd = settings.BetaEnd, PredictionType = settings.PredictionType,
            TimestepSpacing = settings.TimestepSpacing, RescaleBetasZeroSnr = settings.RescaleBetasZeroSnr
        };
        _times = schedule.Timesteps(steps);
        _alpha = schedule.Alphas(settings.SnrShiftScale);
        _final = settings.SetAlphaToOne ? 1 : _alpha[0];
    }

    internal int Tick(int index) => (int)_times[index];

    internal Tensor Solve(Tensor noise, Func<Tensor, int, Tensor> velocity)
    {
        var current = noise.alias();
        for (int i = 0; i < _times.Length; ++i)
        {
            using var scope = NewDisposeScope();
            int time = Tick(i);
            int previous = time - _alpha.Length / _times.Length;
            double alpha = _alpha[time];
            double target = previous < 0 ? _final : _alpha[previous];
            double a = Math.Sqrt((1 - target) / (1 - alpha));
            double b = Math.Sqrt(target) - Math.Sqrt(alpha) * a;
            var prediction = velocity(current, time);
            var original = current * Math.Sqrt(alpha) - prediction * Math.Sqrt(1 - alpha);
            var next = current * a + original * b;
            current.Dispose();
            current = next.MoveToOuterDisposeScope();
        }
        return current;
    }
}
