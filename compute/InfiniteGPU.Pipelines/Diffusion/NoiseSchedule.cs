using System.Text.Json.Serialization;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

internal sealed record NoiseSchedule
{
    [JsonPropertyName("_class_name")] public string Scheduler { get; init; } = "DDIMScheduler";
    public int NumTrainTimesteps { get; init; } = 1000;
    public double BetaStart { get; init; } = .00085;
    public double BetaEnd { get; init; } = .012;
    public string BetaSchedule { get; init; } = "scaled_linear";
    public string PredictionType { get; init; } = "epsilon";
    public bool SetAlphaToOne { get; init; }
    public bool SkipPrkSteps { get; init; }
    public int StepsOffset { get; init; }
    public double? SigmaMax { get; init; }
    public double? SigmaMin { get; init; }
    public string TimestepType { get; init; } = "discrete";
    public string TimestepSpacing { get; init; } = "linspace";
    public bool UseKarrasSigmas { get; init; }

    private double[] Alphas()
    {
        if (NumTrainTimesteps <= 1 || !(BetaStart > 0 && BetaEnd < 1 && BetaStart <= BetaEnd))
            throw new InvalidDataException("Invalid training noise schedule.");
        var result = new double[NumTrainTimesteps];
        double cumulative = 1;
        for (int i = 0; i < result.Length; i++)
        {
            double ratio = i / (result.Length - 1d);
            double beta = BetaSchedule switch
            {
                "linear" => BetaStart + (BetaEnd - BetaStart) * ratio,
                "scaled_linear" => Math.Pow(Math.Sqrt(BetaStart) * (1 - ratio) + Math.Sqrt(BetaEnd) * ratio, 2),
                _ => throw new NotSupportedException("Unsupported noise schedule.")
            };
            result[i] = cumulative *= 1 - beta;
        }
        return result;
    }

    private double[] Timesteps(int steps)
    {
        if (steps < 1 || steps > NumTrainTimesteps) throw new InvalidDataException("Invalid number of denoising steps.");
        return Enumerable.Range(0, steps).Select(i => TimestepSpacing switch
        {
            "trailing" => Math.Round((steps - i) * (double)NumTrainTimesteps / steps) - 1,
            "leading" => Math.Min(NumTrainTimesteps - 1, (steps - 1 - i) * (NumTrainTimesteps / steps) + StepsOffset),
            _ when Scheduler == "PNDMScheduler" => Math.Min(NumTrainTimesteps - 1,
                (steps - 1 - i) * (NumTrainTimesteps / steps) + StepsOffset),
            _ => (1 - i / Math.Max(1d, steps - 1)) * (NumTrainTimesteps - 1)
        }).ToArray();
    }

    internal Tensor Solve(Tensor noise, Tensor? image, double strength, int steps, Func<Tensor, double, Tensor> evaluate)
    {
        var times = Timesteps(steps);
        int start = image is null ? 0 : steps - Math.Clamp((int)(strength * steps), 1, steps);
        var alpha = Alphas();
        return Scheduler switch
        {
            "EulerDiscreteScheduler" => Euler(noise, image, start, times, alpha, evaluate),
            "DDIMScheduler" => Multistep(noise, image, start, times, alpha, false, evaluate),
            "PNDMScheduler" when SkipPrkSteps => Multistep(noise, image, start, times, alpha, true, evaluate),
            _ => throw new NotSupportedException("Unsupported diffusion sampler.")
        };
    }

    private Tensor Multistep(Tensor noise, Tensor? image, int start, double[] times, double[] alpha, bool plms,
        Func<Tensor, double, Tensor> evaluate)
    {
        using var scope = NewDisposeScope();
        double Scale(int i) => i >= times.Length ? (SetAlphaToOne ? 1 : alpha[0]) : alpha[(int)Math.Round(times[i])];
        double initial = Scale(start);
        var current = image is null ? noise.alias() : image * Math.Sqrt(initial) + noise * Math.Sqrt(1 - initial);
        var history = new List<Tensor>(4);
        for (int i = start; i < times.Length; i++)
        {
            using var step = NewDisposeScope();
            double a = Scale(i), b = Scale(i + 1);
            Tensor Update(Tensor prediction)
            {
                var epsilon = PredictionType switch
                {
                    "epsilon" => prediction,
                    "v_prediction" => Math.Sqrt(a) * prediction + Math.Sqrt(1 - a) * current,
                    _ => throw new NotSupportedException("Unsupported denoising target.")
                };
                double gain = Math.Sqrt(b / a);
                return current * gain + epsilon * (Math.Sqrt(1 - b) - gain * Math.Sqrt(1 - a));
            }
            var value = evaluate(current, times[i]);
            var estimate = value;
            if (plms)
            {
                if (history.Count == 0 && i + 1 < times.Length)
                    estimate = (value + evaluate(Update(value), times[i + 1])) * .5;
                else if (history.Count == 1) estimate = (3 * value - history[0]) / 2;
                else if (history.Count == 2) estimate = (23 * value - 16 * history[1] + 5 * history[0]) / 12;
                else if (history.Count == 3)
                {
                    estimate = (55 * value - 59 * history[2] + 37 * history[1] - 9 * history[0]) / 24;
                    history[0].Dispose();
                    history.RemoveAt(0);
                }
                history.Add(value.MoveToOuterDisposeScope());
            }
            var next = Update(estimate);
            current.Dispose();
            current = next.MoveToOuterDisposeScope();
        }
        return current.MoveToOuterDisposeScope();
    }

    private Tensor Euler(Tensor noise, Tensor? image, int start, double[] times, double[] alpha,
        Func<Tensor, double, Tensor> evaluate)
    {
        using var scope = NewDisposeScope();
        double[] training = alpha.Select(a => Math.Sqrt((1 - a) / a)).ToArray();
        var sigmas = new double[times.Length + 1];
        for (int i = 0; i < times.Length; i++)
        {
            int from = (int)times[i], to = Math.Min(from + 1, training.Length - 1);
            sigmas[i] = training[from] + (training[to] - training[from]) * (times[i] - from);
        }
        if (UseKarrasSigmas)
        {
            const double rho = 7;
            double low = Math.Pow(SigmaMin ?? sigmas[^2], 1 / rho);
            double high = Math.Pow(SigmaMax ?? sigmas[0], 1 / rho);
            for (int i = 0; i < times.Length; i++)
            {
                double sigma = Math.Pow(high + (low - high) * i / Math.Max(1d, times.Length - 1), rho);
                sigmas[i] = sigma;
                int index = Array.BinarySearch(training, sigma);
                if (index >= 0) times[i] = index;
                else
                {
                    index = Math.Clamp(~index - 1, 0, training.Length - 2);
                    times[i] = index + Math.Clamp(Math.Log(sigma / training[index]) /
                        Math.Log(training[index + 1] / training[index]), 0, 1);
                }
            }
        }
        double scale = sigmas[start];
        var current = image is null ? noise * (TimestepSpacing == "leading" ? Math.Sqrt(1 + scale * scale) : scale) :
            image + noise * scale;
        for (int i = start; i < times.Length; i++)
        {
            using var step = NewDisposeScope();
            double sigma = sigmas[i], denominator = 1 + sigma * sigma;
            double t = TimestepType == "continuous" ? .25 * Math.Log(sigma) : times[i];
            var prediction = evaluate(current / Math.Sqrt(denominator), t);
            var slope = PredictionType switch
            {
                "epsilon" => prediction,
                "v_prediction" => prediction / Math.Sqrt(denominator) + current * (sigma / denominator),
                "sample" => (current - prediction) / sigma,
                _ => throw new NotSupportedException("Unsupported Euler prediction.")
            };
            current.add_(slope * (sigmas[i + 1] - sigma));
        }
        return current.MoveToOuterDisposeScope();
    }
}
