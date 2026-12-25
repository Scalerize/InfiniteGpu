using System.Buffers;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Speech;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Pipelines.Speech;

internal sealed class PcmOutput : IDisposable
{
    private readonly FileStream _stream;
    private readonly int _rate;
    private readonly long _limit;

    public PcmOutput(string path, int rate, PipelineRuntimeLimits limits)
    {
        if (rate < limits.MinSampleRateHz || rate > limits.MaxSampleRateHz)
            throw new InvalidDataException("Model sampling rate is outside server policy.");
        _limit = Math.Min(((long)limits.MaxOutputMiB << 20) - PcmWave.HeaderSize, 2L * rate * limits.MaxAudioOutputSeconds);
        _rate = rate;
        _stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        _stream.Position = PcmWave.HeaderSize;
    }

    public void Append(ReadOnlySpan<float> samples)
    {
        if (2L * samples.Length > _limit - (_stream.Position - PcmWave.HeaderSize))
            throw new InvalidDataException("PCM result exceeds MaxAudioOutputSeconds or MaxOutputMiB.");
        short[] buffer = ArrayPool<short>.Shared.Rent(samples.Length);
        try
        {
            for (int i = 0; i < samples.Length; i++)
            {
                if (!float.IsFinite(samples[i])) throw new InvalidDataException("Non-finite PCM value.");
                buffer[i] = (short)Math.Clamp(MathF.Round(samples[i] * 32768f), short.MinValue, short.MaxValue);
            }
            _stream.Write(MemoryMarshal.AsBytes(buffer.AsSpan(0, samples.Length)));
        }
        finally { ArrayPool<short>.Shared.Return(buffer, clearArray: true); }
    }

    public void Complete()
    {
        Span<byte> header = stackalloc byte[PcmWave.HeaderSize];
        int bytes = checked((int)(_stream.Position - PcmWave.HeaderSize));
        if (bytes == 0) throw new InvalidDataException("Empty PCM output.");
        PcmWave.WriteHeader(header, _rate, bytes);
        _stream.Position = 0;
        _stream.Write(header);
    }

    public void Dispose() => _stream.Dispose();
}
