using InfiniteGPU.Compute.Planning;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

/// <summary>Flow matching in sigma space. UniPC uses a second-order predictor and its endpoint correction.</summary>
internal sealed class FlowSolver(FlowSettings settings, int steps)
{
    private readonly FlowClock _clock = settings.Clock();
    private bool UniPc => _clock.UniPc;
    private double Shift => _clock.Shift;
    internal int Tick(int index) => (int)_clock.Time(steps, index);

    internal Tensor Solve(Tensor noise, Func<Tensor, int, Tensor> evaluate) =>
        Advance([noise], 0, steps, evaluate)[0];

    // Pipelines supplying their own uniform sigma grid shift float32 levels
    // before projecting the timestep. Rounding them to integer ticks changes
    // the timestep features and the entire trajectory.
    internal Tensor UniformEuler(Tensor noise, Func<Tensor, float, Tensor> evaluate) =>
        Integrate([noise], 0, steps, (x, time) => evaluate(x, (float)time), true)[0];

    internal Tensor[] Advance(ReadOnlySpan<Tensor> history, int first, int end, Func<Tensor, int, Tensor> evaluate) =>
        Integrate(history, first, end, (x, time) => evaluate(x, (int)time), false);

    internal FlowCheckpoint Split(double threshold)
    {
        Validate(false);
        int left = _clock.Split(steps, threshold);
        long shift = BitConverter.DoubleToInt64Bits(Shift), ratio = BitConverter.DoubleToInt64Bits(threshold);
        return new(left, HistoryCount(left), [steps, left, settings.NumTrainTimesteps,
            UniPc ? settings.SolverOrder : 0, settings.NativeFlow ? 1 : 0, (int)shift, (int)(shift >> 32),
            (int)ratio, (int)(ratio >> 32)]);
    }

    private int HistoryCount(int offset) =>
        !UniPc || offset == 0 || offset == steps ? 1 : offset == 1 || settings.SolverOrder == 1 ? 3 : 4;

    private void Validate(bool uniform)
    {
        if (uniform && (UniPc || settings.NativeFlow) ||
            !UniPc && settings.Scheduler != "FlowMatchEulerDiscreteScheduler" ||
            UniPc && (settings.PredictionType != "flow_prediction" || settings.SolverOrder is not (1 or 2)))
            throw new NotSupportedException("Unsupported flow solver.");
        if (!(Shift > 0) || !double.IsFinite(Shift) || settings.NumTrainTimesteps <= 1 || steps <= 0)
            throw new InvalidDataException("Invalid flow schedule.");
    }

    private double Grid(int index, bool uniform) => _clock.Grid(steps, index, uniform);
    private double Time(int index, bool uniform) => _clock.Time(steps, index, uniform);

    private Tensor[] Integrate(ReadOnlySpan<Tensor> history, int first, int end,
        Func<Tensor, double, Tensor> evaluate, bool uniform)
    {
        Validate(uniform);
        if (first < 0 || end < first || end > steps || history.Length != HistoryCount(first))
            throw new InvalidDataException("Invalid flow integration interval.");
        using var solve = NewDisposeScope();
        double Sigma(int index) => settings.NativeFlow ? (float)Grid(index, uniform) : Grid(index, uniform);

        Tensor sample = history[0].alias();
        Tensor? previous = history.Length >= 3 ? history[1].alias() : null;
        Tensor? previousSample = history.Length >= 3 ? history[2].alias() : null;
        Tensor? older = history.Length == 4 ? history[3].alias() : null;
        static double LogOdds(double x) => Math.Log((1 - x) / x);
        for (int i = first; i < end; i++)
        {
            using var iteration = NewDisposeScope();
            double current = Sigma(i), next = Sigma(i + 1);
            var velocity = evaluate(sample, Time(i, uniform));
            if (!UniPc)
            {
                sample.add_(velocity * (next - current));
                continue;
            }

            // In flow matching, alpha = 1 - sigma. The base update reduces to linear interpolation.
            var clean = sample - velocity * current;
            if (previous is not null)
            {
                double old = Sigma(i - 1), amount = 1 - current / old;
                var delta = clean - previous;
                Tensor correction;
                if (older is null || settings.SolverOrder == 1) correction = 0.5 * delta;
                else
                {
                    double h = LogOdds(old) - LogOdds(current);
                    double r = (LogOdds(old) - LogOdds(Sigma(i - 2))) / h;
                    double b = double.ExpM1(h), phi = b / h - 1;
                    double total = phi / b, back = (2 * phi / h - 1 - phi) / (b * (r - 1));
                    correction = back / r * (older - previous) + (total - back) * delta;
                }
                sample.copy_(previousSample! * (1 - amount) + (previous + correction) * amount);
            }
            previousSample?.Dispose();
            previousSample = sample.clone().MoveToOuterDisposeScope();
            var estimate = clean;
            if (i > 0 && i < steps - 1 && settings.SolverOrder == 2)
            {
                double ratio = (LogOdds(Sigma(i - 1)) - LogOdds(current)) / (LogOdds(next) - LogOdds(current));
                estimate = clean + (previous! - clean) * (0.5 / ratio);
            }
            sample.mul_(next / current).add_(estimate * (1 - next / current));
            older?.Dispose();
            older = previous;
            previous = clean.MoveToOuterDisposeScope();
        }
        return HistoryCount(end) switch
        {
            1 => [sample.MoveToOuterDisposeScope()],
            3 => [sample.MoveToOuterDisposeScope(), previous!.MoveToOuterDisposeScope(),
                previousSample!.MoveToOuterDisposeScope()],
            _ => [sample.MoveToOuterDisposeScope(), previous!.MoveToOuterDisposeScope(),
                previousSample!.MoveToOuterDisposeScope(), older!.MoveToOuterDisposeScope()]
        };
    }
}
