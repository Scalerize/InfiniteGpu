using System.Text.Json;
using InfiniteGPU.Compute.Speech;

namespace InfiniteGPU.Compute.Planning;

/// <summary>Bound mono input, resampled output and polyphase filters before the worker opens a WAV blob.</summary>
public readonly record struct WaveformBudget(int Samples, long BufferBytes)
{
    public const int SpeechRate = 16000, PatchRate = 48000;
    public const int ReadBytes = 1 << 16, FileBufferBytes = 4096;

    internal static int ReadRate(JsonElement settings, int fallback)
    {
        if (settings.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid audio processor.");
        if (!settings.TryGetProperty("sampling_rate", out var value)) return fallback;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int rate) || rate <= 0)
            throw new InvalidDataException("Invalid audio sampling rate.");
        return rate;
    }

    public static WaveformBudget Estimate(long fileBytes, int rate, int seconds, int minimumRate, int maximumRate,
        int contextSamples = int.MaxValue, int windowSamples = 0, int compressedFrames = 0)
    {
        if (fileBytes < 0 || seconds < 1 || minimumRate < 1 || maximumRate < minimumRate || contextSamples < 1 ||
            windowSamples < 0 || windowSamples > 0 && rate < 1 || compressedFrames < 0)
            throw new ArgumentOutOfRangeException();
        checked
        {
            // A mixed batch can contain both compressed input and eight-bit mono PCM.
            long source = Math.Min(Math.Max(compressedFrames, fileBytes - PcmWave.HeaderSize), (long)seconds * maximumRate);
            int target = rate > 0 ? rate : maximumRate;
            long limit = Math.Min(Math.Min(contextSamples, Array.MaxLength), (long)seconds * target);
            int samples = (int)Math.Min(limit, Resampled(source, minimumRate, target));
            int live = windowSamples > 0 ? Math.Min(samples, windowSamples) : samples;
            long fileBuffer = windowSamples > 0 ? ReadBytes + FileBufferBytes : 0;
            if (compressedFrames > 0) fileBuffer += FlacHeader.DecoderBufferBytes;
            // The worker reuses the decoded buffer without a filter or destination array at equal rates.
            if (minimumRate == target && maximumRate == target)
                return new(samples, fileBuffer + (long)live * sizeof(float));
            if (rate > 0) source = Math.Min(source, (long)samples * maximumRate / rate);
            if (windowSamples > 0) source = Math.Min(source, SourceCapacity(live, maximumRate, rate));
            // At most one filter per destination phase. If the processor rate is unknown,
            // 2 * ceil(16 / cutoff) * rate is bounded by 36 * maximumRate.
            long filters = rate > 0 ? 2L * Radius(Cutoff(maximumRate, rate)) * Math.Min(rate, samples) :
                36L * maximumRate;
            if (samples == 0 || minimumRate == maximumRate) filters = 0;
            return new(samples, fileBuffer + (source + live + filters) * sizeof(float));
        }
    }

    // At an arbitrary phase the centers of k consecutive samples span at most ceil((k-1) * ratio).
    // Both sides must include the complete filter, even if a window starts between source frames.
    public static long SourceCapacity(int count, int sourceRate, int rate) => count <= 0 ? 0 :
        checked(Resampled(count - 1, rate, sourceRate) + 2L * Radius(Cutoff(sourceRate, rate)));

    public static long Resampled(long samples, int sourceRate, int rate) =>
        checked((samples * rate + sourceRate - 1) / sourceRate);

    public static double Cutoff(int sourceRate, int rate) => 0.96 * Math.Min(1d, (double)rate / sourceRate);
    public static int Radius(double cutoff) => checked((int)Math.Ceiling(16 / cutoff));

    public static int Frames(int samples, int fourier, int hop) =>
        checked(1 + (int)((Math.Max(0, samples - fourier) + hop - 1L) / hop));

    public static int ContextSamples(int positions, int stride, int fourier, int hop)
    {
        if (positions < 1 || stride < 1 || fourier < 2 || hop < 1)
            throw new InvalidDataException("Invalid audio encoder geometry.");
        long lastFrame = Math.Min(Array.MaxLength, (long)positions * stride - 1);
        return (int)Math.Min(Array.MaxLength, fourier + lastFrame * hop);
    }
}
