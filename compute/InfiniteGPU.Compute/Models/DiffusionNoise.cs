using System.Text.Json.Serialization;

namespace InfiniteGPU.Compute.Models;

/// <summary>Noise coefficients are computed from the pinned scheduler definition.
/// The same validation applies during inspection and when starting a worker.</summary>
public record DiffusionNoise
{
    private readonly string? _spacing;
    private readonly bool? _final;
    [JsonPropertyName("_class_name")] public string Scheduler { get; init; } = "DDIMScheduler";
    public int NumTrainTimesteps { get; init; } = 1000;
    public double BetaStart { get; init; } = .0001;
    public double BetaEnd { get; init; } = .02;
    public string BetaSchedule { get; init; } = "linear";
    public double[]? TrainedBetas { get; init; }
    public string PredictionType { get; init; } = "epsilon";
    public bool SetAlphaToOne { get => _final ?? Scheduler == "DDIMScheduler"; init => _final = value; }
    public bool SkipPrkSteps { get; init; }
    public int StepsOffset { get; init; }
    public double? SigmaMax { get; init; }
    public double? SigmaMin { get; init; }
    public string TimestepType { get; init; } = "discrete";
    public string TimestepSpacing
    {
        get => _spacing ?? (Scheduler == "EulerDiscreteScheduler" ? "linspace" : "leading");
        init => _spacing = value;
    }
    public bool UseKarrasSigmas { get; init; }
    public bool UseExponentialSigmas { get; init; }
    public bool UseBetaSigmas { get; init; }
    public string InterpolationType { get; init; } = "linear";
    public string FinalSigmasType { get; init; } = "zero";
    public bool RescaleBetasZeroSnr { get; init; }
    public bool Thresholding { get; init; }
    public bool ClipSample { get; init; } = true;
    public double ClipSampleRange { get; init; } = 1;

    public void Validate()
    {
        if (NumTrainTimesteps is < 2 or > 1_000_000 ||
            TrainedBetas != null && (TrainedBetas.Length != NumTrainTimesteps ||
                TrainedBetas.Any(x => !(x > 0 && x < 1))) ||
            TrainedBetas == null && (BetaSchedule is not ("linear" or "scaled_linear" or "squaredcos_cap_v2") ||
                !(BetaStart > 0 && BetaStart <= BetaEnd && BetaEnd < 1)) ||
            StepsOffset < 0 || StepsOffset >= NumTrainTimesteps ||
            TimestepSpacing is not ("leading" or "linspace" or "trailing") ||
            PredictionType is not ("epsilon" or "sample" or "v_prediction") ||
            Scheduler is not ("DDIMScheduler" or "EulerDiscreteScheduler" or "PNDMScheduler") ||
            Scheduler == "DDIMScheduler" && (Thresholding || ClipSample && !(ClipSampleRange > 0) ||
                RescaleBetasZeroSnr && PredictionType == "epsilon") ||
            Scheduler == "PNDMScheduler" && (!SkipPrkSteps || PredictionType == "sample" ||
                RescaleBetasZeroSnr || TimestepSpacing != "leading") ||
            Scheduler == "EulerDiscreteScheduler" && (TimestepType is not ("discrete" or "continuous") ||
                TimestepType == "continuous" && PredictionType != "v_prediction" ||
                InterpolationType != "linear" || UseExponentialSigmas || UseBetaSigmas ||
                FinalSigmasType is not ("zero" or "sigma_min") || SigmaMin is <= 0 || SigmaMax is <= 0 ||
                SigmaMax < SigmaMin))
            throw new NotSupportedException("Unsupported noise schedule or prediction settings.");
    }

    public double[] Alphas(double snrShift = 1)
    {
        Validate();
        if (!(snrShift > 0) || !double.IsFinite(snrShift)) throw new InvalidDataException("Invalid SNR shift.");
        var result = new double[NumTrainTimesteps];
        double cumulative = 1, start = Math.Sqrt(BetaStart);
        double slope = (Math.Sqrt(BetaEnd) - start) / (result.Length - 1);
        double Cosine(int step) => Math.Pow(Math.Cos((step / (double)result.Length + .008) / 1.008 * Math.PI / 2), 2);
        for (int i = 0; i < result.Length; i++)
        {
            double beta = TrainedBetas != null ? TrainedBetas[i] : BetaSchedule switch
            {
                "linear" => BetaStart + (BetaEnd - BetaStart) * i / (result.Length - 1d),
                "scaled_linear" => (start + i * slope) * (start + i * slope),
                "squaredcos_cap_v2" => Math.Min(.999, 1 - Cosine(i + 1) / Cosine(i)),
                _ => throw new NotSupportedException("Unsupported beta function.")
            };
            cumulative *= 1 - beta;
            result[i] = cumulative / (snrShift + (1 - snrShift) * cumulative);
        }
        if (RescaleBetasZeroSnr)
        {
            double first = Math.Sqrt(result[0]), terminal = Math.Sqrt(result[^1]);
            double ratio = first / (first - terminal);
            for (int i = 0; i < result.Length; i++)
            {
                double adjusted = (Math.Sqrt(result[i]) - terminal) * ratio;
                result[i] = adjusted * adjusted;
            }
            if (Scheduler == "EulerDiscreteScheduler") result[^1] = 1d / (1 << 24);
        }
        if (result.Any(a => !(a >= 0 && a < 1)) || !RescaleBetasZeroSnr && result[^1] == 0)
            throw new InvalidDataException("Invalid cumulative noise schedule.");
        return result;
    }

    public double[] Timesteps(int steps)
    {
        Validate();
        if (steps < 1 || steps > NumTrainTimesteps) throw new InvalidDataException("Invalid number of denoising steps.");
        double Linear(int i) => steps == 1 ? 0 : (steps - 1 - i) * (NumTrainTimesteps - 1d) / (steps - 1);
        var times = Enumerable.Range(0, steps).Select(i => TimestepSpacing switch
        {
            "trailing" => Math.Round(NumTrainTimesteps - i * ((double)NumTrainTimesteps / steps)) - 1,
            "leading" => (steps - 1 - i) * (NumTrainTimesteps / steps) + StepsOffset,
            _ when Scheduler == "EulerDiscreteScheduler" => Linear(i),
            _ => Math.Round(Linear(i))
        }).ToArray();
        if (times[0] >= NumTrainTimesteps || times[^1] < 0)
            throw new InvalidDataException("The selected time offset exceeds the training schedule.");
        return times;
    }
}
