namespace InfiniteGPU.Compute.Transport;

/// <summary>Passive measurements for one ordered channel. No probes, wall-clock synchronization or payload logging.</summary>
public readonly record struct LinkSample(double? RoundTripMs, double? MegabitsPerSecond, int Exchanges);

public sealed class LinkStatistics
{
    private const int Capacity = 32;
    private const int SmallLimit = 8192;
    private const int LargeLimit = 16384;
    private readonly double[] _small = new double[Capacity];
    private readonly (int Bytes, double Milliseconds)[] _bulk = new (int, double)[Capacity];
    private int _smallCount;
    private int _bulkCount;

    // One writer per RemoteStage, sampled after the last operation. Work time is measured by the remote process.
    public void Observe(int bytes, double elapsedMs, double workMs)
    {
        if (bytes <= 0 || !double.IsFinite(elapsedMs) || !double.IsFinite(workMs) ||
            workMs <= 0 || elapsedMs <= workMs || elapsedMs > 300_000) return;
        var delay = elapsedMs - workMs;
        if (bytes <= SmallLimit) _small[_smallCount++ % Capacity] = delay;
        if (bytes >= LargeLimit) _bulk[_bulkCount++ % Capacity] = (bytes, delay);
    }

    public LinkSample Read()
    {
        Span<double> window = stackalloc double[Capacity];
        int n = Math.Min(Capacity, _smallCount);
        double? latency = null;
        if (n > 0)
        {
            _small.AsSpan(0, n).CopyTo(window);
            window[..n].Sort();
            // The lower quartile avoids queued/JIT outliers while remaining insensitive to a single optimistic sample.
            latency = Math.Clamp(window[n / 4], 0.1, 10000);
        }
        int count = 0;
        for (int i = 0; i < Math.Min(Capacity, _bulkCount); i++)
        {
            var (bytes, ms) = _bulk[i];
            // If no small RPC was sent this is a conservative goodput including latency.
            double payMs = ms - Math.Min(latency ?? 0, ms * 0.9);
            window[count++] = Math.Clamp(bytes * 0.008 / payMs, 0.01, 100000);
        }
        window[..count].Sort();
        return new(latency, count > 0 ? window[(count - 1) / 2] : null, _smallCount + _bulkCount);
    }
}
