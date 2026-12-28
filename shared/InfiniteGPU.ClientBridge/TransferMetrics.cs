using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.ClientBridge;

public readonly record struct TransferSnapshot(double? DownloadMbps, double? UploadMbps, long Revision)
{
    public DeviceMeasurementsDto ApplyTo(DeviceMeasurementsDto sample) => sample with
    {
        NetworkDownlinkMbps = DownloadMbps,
        NetworkUplinkMbps = UploadMbps
    };
}

/// <summary>Goodput on useful completed transfers only. Each direction ages independently.</summary>
public sealed class TransferMetrics(TimeProvider? time = null)
{
    private readonly TimeProvider _clock = time ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly Direction _down = new();
    private readonly Direction _up = new();
    private long _revision;

    public long Start() => _clock.GetTimestamp();

    public void Complete(bool upload, long bytes, long started) =>
        Record(upload, bytes, _clock.GetElapsedTime(started));

    public void Record(bool upload, long bytes, TimeSpan duration)
    {
        if (bytes < 128 * 1024 || duration.TotalMilliseconds < 1 || duration.TotalMinutes > 60) return;
        double mbps = bytes * 8e-6 / duration.TotalSeconds;
        if (mbps is <= 0 or > 100000 || !double.IsFinite(mbps)) return;
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            var lane = upload ? _up : _down;
            lane.Add(now, mbps);
            _revision++;
        }
    }

    public TransferSnapshot Read()
    {
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            return new TransferSnapshot(_down.Read(now), _up.Read(now), _revision);
        }
    }

    private sealed class Direction
    {
        private readonly (DateTimeOffset At, double Mbps)[] _recent = new (DateTimeOffset, double)[9];
        private int _next;
        public void Add(DateTimeOffset now, double mbps)
        {
            _recent[_next] = (now, mbps);
            _next = (_next + 1) % _recent.Length;
        }

        public double? Read(DateTimeOffset now)
        {
            Span<double> window = stackalloc double[_recent.Length];
            int count = 0;
            foreach (var item in _recent)
                if (item.Mbps > 0 && item.At <= now && now - item.At < TimeSpan.FromMinutes(15))
                    window[count++] = item.Mbps;
            if (count == 0) return null;
            window[..count].Sort();
            return (window[count / 2] + window[(count - 1) / 2]) * 0.5;
        }
    }
}
