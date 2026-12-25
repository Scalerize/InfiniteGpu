using System.Text.Json;
using System.Text.Json.Serialization;

namespace InfiniteGPU.Compute.Planning;

/// <summary>One front-end description for admission and execution, including the standalone processor fallback.</summary>
public sealed record HybridAudioFilter(int FeatureSize = 128, int SamplingRate = 16000, int HopLength = 160,
    [property: JsonPropertyName("n_fft")] int Fourier = 400, int WinLength = 400, int EncoderStride = 8,
    double LogFloor = -12, double NormalizationOffset = 4, double NormalizationDivisor = 4)
{
    public const string Processor = "processor_config.json";
    public const string Standalone = "preprocessor_config.json";

    public static HybridAudioFilter Read(JsonElement source, bool standalone)
    {
        var settings = source;
        if (!standalone && !source.TryGetProperty("feature_extractor", out settings)) return new();
        var filter = settings.Deserialize<HybridAudioFilter>(HybridModel.Options) ??
            throw new InvalidDataException("Missing hybrid acoustic processor.");
        filter.Validate();
        return filter;
    }

    public int Frames(int samples)
    {
        if (samples < 1) throw new InvalidDataException("Missing audio samples.");
        Validate();
        return WaveformBudget.Frames(samples, Fourier, HopLength);
    }

    // One preceding encoder interval supplies the complete causal convolution context.
    public static long TileFrames(int tile, int stride) => (Math.Max(1L, tile / stride) + 1) * stride;

    public static int InputWindow(int tile, int stride, int fourier, int hop) =>
        (int)Math.Min(Array.MaxLength, checked(fourier + (TileFrames(tile, stride) - 1) * hop));

    private void Validate()
    {
        if (FeatureSize < 1 || SamplingRate < 1 || HopLength < 1 || Fourier < 2 ||
            WinLength < 1 || WinLength > Fourier || EncoderStride != 8 || !double.IsFinite(LogFloor) ||
            !double.IsFinite(NormalizationOffset) || !double.IsFinite(NormalizationDivisor) || NormalizationDivisor <= 0)
            throw new InvalidDataException("Invalid hybrid acoustic front end.");
    }
}
