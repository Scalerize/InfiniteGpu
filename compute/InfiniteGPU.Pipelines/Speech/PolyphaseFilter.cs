using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Pipelines.Speech;

/// <summary>Band-limited conversion with phases indexed from the start of the recording.
/// A clipped read uses the same taps and accumulation order as the corresponding full signal.</summary>
internal sealed class PolyphaseFilter
{
    private readonly int _sourceRate, _rate, _period, _radius;
    private readonly float[] _phases;

    internal PolyphaseFilter(int sourceRate, int rate, int samples, CancellationToken ct)
    {
        _sourceRate = sourceRate;
        _rate = rate;
        double cutoff = WaveformBudget.Cutoff(sourceRate, rate);
        _radius = WaveformBudget.Radius(cutoff);
        int divisor = sourceRate, remainder = rate;
        while (remainder != 0) (divisor, remainder) = (remainder, divisor % remainder);
        _period = rate / divisor;
        int count = Math.Min(samples, _period);
        _phases = GC.AllocateUninitializedArray<float>(checked(count * 2 * _radius));
        for (int i = 0; i < count; ++i)
        {
            if ((i & 1023) == 0) ct.ThrowIfCancellationRequested();
            var taps = _phases.AsSpan(i * 2 * _radius, 2 * _radius);
            int phase = (int)((long)i * sourceRate % rate);
            double sum = 0;
            for (int j = 0; j < taps.Length; j++)
            {
                double d = j - _radius + 1 - (double)phase / rate;
                double a = Math.PI * cutoff * d;
                double window = 0.5 * (1 + Math.Cos(Math.PI * d / _radius));
                sum += taps[j] = (float)(window * (Math.Abs(a) < 1e-12 ? 1 : Math.Sin(a) / a));
            }
            for (int j = 0; j < taps.Length; j++) taps[j] /= (float)sum;
        }
    }

    private long Center(int index) => (long)index * _sourceRate / _rate;

    internal (int First, int Count) Required(int offset, int count, int sourceLength)
    {
        int first = (int)Math.Max(0, Center(offset) - _radius + 1);
        int end = (int)Math.Min(sourceLength, Center(checked(offset + count - 1)) + _radius + 1);
        return (first, end - first);
    }

    internal void Convert(ReadOnlySpan<float> input, int sourceOffset, Span<float> output, int offset,
        CancellationToken ct)
    {
        for (int i = 0; i < output.Length; ++i)
        {
            if ((i & 65535) == 0) ct.ThrowIfCancellationRequested();
            int index = offset + i;
            int first = (int)Center(index) - sourceOffset - _radius + 1;
            var taps = _phases.AsSpan(index % _period * 2 * _radius, 2 * _radius);
            int end = (int)Math.Min(taps.Length, (long)input.Length - first);
            float sample = 0;
            for (int j = Math.Max(0, -first); j < end; j++) sample += input[first + j] * taps[j];
            if (!float.IsFinite(sample)) throw new InvalidDataException("Non-finite resampled audio.");
            output[i] = sample;
        }
    }
}
