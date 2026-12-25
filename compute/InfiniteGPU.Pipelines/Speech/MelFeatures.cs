using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Planning;
using TorchSharp;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Speech;

internal sealed record AcousticSettings
{
    public int SamplingRate { get; init; } = WaveformBudget.SpeechRate;
    public int HopLength { get; init; } = SpeechEncoderGeometry.DefaultHop;
    public int FeatureSize { get; init; } = 80;
    [JsonPropertyName("n_fft")] public int Fft { get; init; } = SpeechEncoderGeometry.DefaultFft;
    public bool DoNormalize { get; init; }
    public float[][]? MelFilters { get; init; }
}

internal static class MelFeatures
{
    internal static Tensor Whisper(ReadOnlySpan<float> samples, int first, int frames, int bands, AcousticSettings settings)
    {
        using var scope = NewDisposeScope();
        int length = checked(frames * settings.HopLength);
        var padded = zeros(length);
        int count = Math.Min(length, samples.Length - first);
        padded.narrow(0, 0, count).copy_(tensor(samples.Slice(first, count).ToArray()));
        var window = hann_window(settings.Fft);
        var spectrum = stft(padded, settings.Fft, settings.HopLength, settings.Fft, window,
            center: true, pad_mode: PaddingModes.Reflect, normalized: false, onesided: true, return_complex: true);
        var powers = spectrum.abs().square().narrow(1, 0, frames);
        var filters = Filters(settings, bands);
        var log = filters.matmul(powers).clamp_min_(1e-10).log10();
        log = maximum(log, log.max() - 8).add_(4).div_(4);
        return log.unsqueeze(0).MoveToOuterDisposeScope();
    }

    private static Tensor Filters(AcousticSettings settings, int bands)
    {
        int frequencies = settings.Fft / 2 + 1;
        if (settings.MelFilters is { } weights)
        {
            var loaded = tensor(weights.SelectMany(x => x).ToArray()).view(weights.Length, -1);
            if (loaded.size(0) == bands && loaded.size(1) == frequencies) return loaded;
            if (loaded.size(0) == frequencies && loaded.size(1) == bands) return loaded.transpose(0, 1);
            throw new InvalidDataException("Incorrect mel filter dimensions.");
        }
        return FilterBank(bands, frequencies, settings.SamplingRate, 0, settings.SamplingRate / 2d);
    }

    internal static Tensor FilterBank(int bands, int frequencies, int rate, double minimum, double maximum,
        bool slaney = true, bool normalized = true, bool triangularMel = false)
    {
        double ToMel(double hz) => !slaney ? 2595 * Math.Log10(1 + hz / 700) :
            hz < 1000 ? hz * 0.015 : 15 + Math.Log(hz / 1000) * (27 / Math.Log(6.4));
        double ToHertz(double mel) => !slaney ? 700 * (Math.Pow(10, mel / 2595) - 1) :
            mel < 15 ? mel / 0.015 : 1000 * Math.Exp((mel - 15) * (Math.Log(6.4) / 27));
        double low = ToMel(minimum), high = ToMel(maximum);
        double[] edges = Enumerable.Range(0, bands + 2).Select(i => ToHertz(low + (high - low) * i / (bands + 1))).ToArray();
        var values = new float[checked(bands * frequencies)];
        for (int b = 0; b < bands; b++)
        {
            double left = edges[b], middle = edges[b + 1], right = edges[b + 2];
            double norm = normalized ? 2 / (right - left) : 1;
            if (triangularMel) (left, middle, right) = (ToMel(left), ToMel(middle), ToMel(right));
            for (int j = 0; j < frequencies; j++)
            {
                double f = rate * (double)j / (2 * (frequencies - 1));
                if (triangularMel) f = ToMel(f);
                values[b * frequencies + j] = (float)(norm * Math.Max(0, Math.Min(
                    (f - left) / (middle - left), (right - f) / (right - middle))));
            }
        }
        return tensor(values).view(bands, frequencies);
    }
}
