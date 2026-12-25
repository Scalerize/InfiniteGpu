using System.Runtime.InteropServices;
using TorchSharp;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Speech;

internal sealed partial class VitsModel
{
    private (Tensor Statistics, long[] Durations, long Frames) Predict(Tensor x, VocoderIntervals intervals)
    {
        using var scope = NewDisposeScope();
        var logs = Durations(x);
        var durations = (logs.exp() / config.SpeakingRate).ceil().to_type(ScalarType.Int64).flatten();
        long frames = 0;
        foreach (long count in MemoryMarshal.Cast<byte, long>(durations.contiguous().bytes))
        {
            if (count < 0 || count > intervals.Remaining - frames)
                throw new InvalidDataException("Predicted duration exceeds MaxAudioOutputSeconds.");
            frames += count;
        }
        intervals.Reserve(frames);
        // Keep statistics at token resolution. Only the active convolution tile is expanded in time.
        var stats = Conv(x, "text_encoder.project");
        return (stats.MoveToOuterDisposeScope(), MemoryMarshal.Cast<byte, long>(durations.contiguous().bytes).ToArray(), frames);
    }

    private Tensor Durations(Tensor x)
    {
        using var scope = NewDisposeScope();
        return (config.UseStochasticDurationPrediction ? Stochastic(x) : Deterministic(x)).MoveToOuterDisposeScope();
    }

    private Tensor Deterministic(Tensor x)
    {
        const string prefix = "duration_predictor";
        if (Speaker(prefix + ".cond") is { } speaker) x = x + speaker;
        for (int i = 1; i <= 2; i++)
        {
            x = Conv(x, $"{prefix}.conv_{i}").relu_();
            x = _weights.Norm(x.transpose(1, 2), $"{prefix}.norm_{i}", 1e-5).transpose(1, 2);
        }
        return Conv(x, prefix + ".proj");
    }

    private Tensor Stochastic(Tensor x)
    {
        const string predictor = "duration_predictor";
        var hidden = Conv(x, predictor + ".conv_pre");
        if (Speaker(predictor + ".cond") is { } speaker) hidden.add_(speaker);
        hidden = Conv(DepthSeparable(hidden, predictor + ".conv_dds"), predictor + ".conv_proj");
        var latent = randn(1, 2, x.size(2)) * config.NoiseScaleDuration;
        // The inverse of flow 1 only changes a channel discarded by the final affine step.
        for (int i = config.DurationPredictorNumFlows; i > 1; i--)
        {
            using var flow = NewDisposeScope();
            var prefix = $"{predictor}.flows.{i}";
            var first = latent.narrow(1, 1, 1);
            var second = latent.narrow(1, 0, 1).contiguous().clone();
            var conditioning = Conv(first, prefix + ".conv_pre") + hidden;
            var parameters = Conv(DepthSeparable(conditioning, prefix + ".conv_dds"), prefix + ".conv_proj")
                .transpose(1, 2).contiguous();
            InverseSpline(MemoryMarshal.Cast<byte, float>(second.bytes), MemoryMarshal.Cast<byte, float>(parameters.bytes),
                config.DurationPredictorFlowBins, config.DurationPredictorTailBound, config.HiddenSize);
            var next = cat([first, second], 1).MoveToOuterDisposeScope();
            latent.Dispose();
            latent = next;
        }
        var scale = _weights[predictor + ".flows.0.log_scale"];
        var shift = _weights[predictor + ".flows.0.translate"];
        return ((latent.flip(1) - shift) * (-scale).exp()).narrow(1, 0, 1);
    }

    private Tensor DepthSeparable(Tensor x, string prefix)
    {
        long dilation = 1;
        for (int i = 0; i < config.DepthSeparableNumLayers; i++)
        {
            using var layer = NewDisposeScope();
            string path = $"{prefix}.convs_dilated.{i}";
            var y = Conv(x, path, dilation, x.size(1));
            dilation = checked(dilation * Kernel(path).size(2));
            y = _weights.Norm(y.transpose(1, 2), $"{prefix}.norms_1.{i}", 1e-5).gelu().transpose(1, 2);
            y = Conv(y, $"{prefix}.convs_pointwise.{i}");
            y = _weights.Norm(y.transpose(1, 2), $"{prefix}.norms_2.{i}", 1e-5).gelu().transpose(1, 2);
            // The input is a private convolution result. Reuse its storage across residual layers.
            x.add_(y);
        }
        return x;
    }

    internal static void InverseSpline(Span<float> values, ReadOnlySpan<float> parameters, int bins, float bound, int hidden)
    {
        const double minimum = 0.001;
        if (bins <= 0 || bins * minimum >= 1 || parameters.Length != checked(values.Length * (3 * bins - 1)))
            throw new InvalidDataException("Invalid spline dimensions.");
        double scale = 1 / Math.Sqrt(hidden);
        Span<double> widths = stackalloc double[bins];
        Span<double> heights = stackalloc double[bins];
        for (int i = 0; i < values.Length; i++)
        {
            double value = values[i];
            if (value <= -bound || value >= bound) continue;
            var logits = parameters.Slice(i * (3 * bins - 1), 3 * bins - 1);
            Sizes(logits[..bins], widths, scale, bound);
            Sizes(logits.Slice(bins, bins), heights, scale, bound);
            int k = 0;
            double x = -bound, y = -bound;
            while (k + 1 < bins && y + heights[k] <= value)
            {
                x += widths[k];
                y += heights[k++];
            }
            double left = k == 0 ? 1 : Derivative(logits[2 * bins + k - 1]);
            double right = k + 1 == bins ? 1 : Derivative(logits[2 * bins + k]);
            double slope = heights[k] / widths[k], offset = value - y;
            double correction = offset * (left + right - 2 * slope);
            double a = heights[k] * (slope - left) + correction;
            double b = heights[k] * left - correction;
            double c = -slope * offset;
            double root = 2 * c / (-b - Math.Sqrt(Math.Max(0, b * b - 4 * a * c)));
            values[i] = (float)(x + root * widths[k]);
        }

        static double Derivative(double x) => minimum + Math.Max(0, x) + Math.Log(1 + Math.Exp(-Math.Abs(x)));

        static void Sizes(ReadOnlySpan<float> raw, Span<double> result, double scale, double bound)
        {
            double max = double.NegativeInfinity, sum = 0;
            foreach (float v in raw) max = Math.Max(v, max);
            for (int i = 0; i < raw.Length; i++) sum += result[i] = Math.Exp((raw[i] - max) * scale);
            for (int i = 0; i < raw.Length; i++)
                result[i] = 2 * bound * (minimum + (1 - minimum * raw.Length) * result[i] / sum);
        }
    }
}
