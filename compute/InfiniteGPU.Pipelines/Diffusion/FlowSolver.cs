using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

/// <summary>Flow matching in sigma space. UniPC uses a second-order predictor and its endpoint correction.</summary>
internal sealed class FlowSolver(FlowSettings settings, int steps)
{
    internal Tensor Solve(Tensor noise, Func<Tensor, int, Tensor> evaluate)
    {
        using var solve = NewDisposeScope();
        bool unipc = settings.Scheduler == "UniPCMultistepScheduler";
        if (!unipc && settings.Scheduler != "FlowMatchEulerDiscreteScheduler" ||
            unipc && (settings.PredictionType != "flow_prediction" || settings.SolverOrder is not (1 or 2)))
            throw new NotSupportedException("Unsupported flow solver.");
        double shift = unipc ? settings.FlowShift : settings.Shift;
        if (!(shift > 0) || !double.IsFinite(shift) || settings.NumTrainTimesteps <= 1 || steps <= 0)
            throw new InvalidDataException("Invalid flow schedule.");

        double Sigma(int index)
        {
            if (index == steps) return 0;
            double v = 1 - index * (1 - 1d / settings.NumTrainTimesteps) / (unipc ? steps : Math.Max(1, steps - 1));
            return unipc && index == 0 ? 1 - 1e-6 : v * shift / (1 + (shift - 1) * v);
        }

        Tensor sample = noise.alias();
        Tensor? previous = null, older = null, previousSample = null;
        static double LogOdds(double x) => Math.Log((1 - x) / x);
        for (int i = 0; i < steps; i++)
        {
            using var iteration = NewDisposeScope();
            double current = Sigma(i), next = Sigma(i + 1);
            var velocity = evaluate(sample, (int)(current * settings.NumTrainTimesteps));
            if (!unipc)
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
        return sample.MoveToOuterDisposeScope();
    }
}
