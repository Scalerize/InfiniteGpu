using System.Text.Json.Serialization;

namespace InfiniteGPU.Compute.Planning;

/// <summary>One definition of centered spectral frames for planning and execution.</summary>
public sealed record AudioPatchSettings
{
    public int SamplingRate { get; init; } = WaveformBudget.PatchRate;
    public int FeatureSize { get; init; } = 64;
    public int FftWindowSize { get; init; } = 1024;
    public int HopLength { get; init; } = 480;
    public double FrequencyMin { get; init; } = 50;
    public double FrequencyMax { get; init; } = 14000;
    [JsonPropertyName("max_length_s")] public int Seconds { get; init; } = 10;
    public string Padding { get; init; } = "repeatpad";
    public double? TopDb { get; init; }

    [JsonIgnore] public int Samples => checked(Seconds * SamplingRate);

    public void Validate(int bands)
    {
        long samples = (long)Seconds * SamplingRate;
        if (SamplingRate < 1 || Seconds < 1 || samples > Array.MaxLength || bands < 1 || FeatureSize != bands ||
            HopLength < 1 || FftWindowSize < 2 || FftWindowSize > Array.MaxLength || samples <= FftWindowSize / 2 ||
            (long)bands * (FftWindowSize / 2 + 1) > Array.MaxLength ||
            !double.IsFinite(FrequencyMin) || !double.IsFinite(FrequencyMax) || FrequencyMin < 0 ||
            FrequencyMax <= FrequencyMin || TopDb is { } db && (!double.IsFinite(db) || db < 0) ||
            Padding is not ("pad" or "repeat" or "repeatpad"))
            throw new InvalidDataException("Incompatible spectrogram settings.");
    }

    // Centering reflects floor(FFT / 2) samples at each edge, including for odd FFT lengths.
    public int Frames(int samples) => checked(1 + (samples - FftWindowSize % 2) / HopLength);

    // The resized global view uses two neighbours per output row and the local views
    // use three rows. A decibel floor requires the maximum over the entire recording.
    public int RequiredFrames(int available) => TopDb != null ? available :
        (int)Math.Min(available, 5L * Frames(Samples));

    public int Tile(int frames, int requested)
    {
        if (frames < 1 || requested < 1) throw new ArgumentOutOfRangeException();
        int addressable = (Array.MaxLength - FftWindowSize) / Math.Max(HopLength, FftWindowSize) + 1;
        return Math.Min(Math.Min(frames, requested), addressable);
    }

    // A short recording is repeated or padded once. For longer ones the largest contiguous
    // read spans one FFT tile, plus the endpoint reflected by an even-width transform.
    public int InputWindow(int requested) => (int)Math.Min(Array.MaxLength, Math.Max(Samples,
        FftWindowSize + 1L + (Tile(int.MaxValue, requested) - 1L) * HopLength));

    internal long Workspace(int sampleLimit, bool fusion, int requested)
    {
        if (sampleLimit < 0) throw new ArgumentOutOfRangeException(nameof(sampleLimit));
        checked
        {
            long length = Samples;
            int window = Frames(Samples);
            int total = fusion ? Frames(Math.Max(Samples, sampleLimit)) : window;
            int needed = RequiredFrames(total);
            long rows = Tile(needed, requested);
            int step = needed < total ? Math.Max(HopLength, FftWindowSize) : HopLength;
            long frequencies = FftWindowSize / 2L + 1, bands = FeatureSize;
            // Padded input, reflected tile, native FFT, power, matrix product and filter bank.
            long signal = length + 2 * (FftWindowSize + (rows - 1) * step);
            long spectrum = rows * (2L * FftWindowSize + 8 * frequencies + 2 * bands);
            long filters = 2 * frequencies * bands + FftWindowSize + 2 * (bands + 2);
            // Three local crops, two interpolation neighbours and a global view. No term
            // scales with the full recording after the raw waveform has been admitted.
            long views = (long)window * (fusion ? 10 * bands + 12 : 2 * bands);
            return sizeof(float) * (signal + spectrum + filters + views);
        }
    }
}
