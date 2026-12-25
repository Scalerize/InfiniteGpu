using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Speech;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines.Speech;

/// <summary>Single in-memory pass used to check the worker's seekable waveform windows.</summary>
internal static class WaveReference
{
    internal static float[] Decode(byte[] file, int targetRate, PipelineRuntimeLimits limits, CancellationToken ct,
        int contextSamples = int.MaxValue)
    {
        ct.ThrowIfCancellationRequested();
        if (file.LongLength > (long)limits.MaxAudioMiB << 20 ||
            !WaveHeader.TryRead(file, file.LongLength, out var wave, ct))
            throw new InvalidDataException("Invalid WAVE header.");
        WaveformSource.CheckLength(wave, targetRate, limits, contextSamples);
        var decoded = new float[wave.Frames];
        WaveSamples.Decode(file.AsSpan(wave.Offset, checked(wave.Frames * wave.FrameBytes)), decoded, wave, 0, true, ct);
        return Resample(decoded, wave.SampleRate, targetRate, ct);
    }

    internal static float[] Resample(float[] input, int sourceRate, int rate, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (sourceRate == rate) return input;
        int length = checked((int)WaveformBudget.Resampled(input.Length, sourceRate, rate));
        var result = new float[length];
        new PolyphaseFilter(sourceRate, rate, length, ct).Convert(input, 0, result, 0, ct);
        return result;
    }
}
