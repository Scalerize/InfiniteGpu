using System;

namespace InfiniteGPU.Desktop.Services;

internal readonly record struct SharingSnapshot(bool SignedIn, bool Enabled, bool Direct, int LastHour, long Generation);

/// <summary>Permission belongs to one signed-in desktop session. A stale dialog cannot enable another account.</summary>
internal sealed class SharingSession
{
    private readonly object _gate = new();
    private readonly (long Minute, int Count)[] _buckets = new (long, int)[60];
    private long _generation;
    private bool _authenticated;
    private bool _active;
    private bool _direct;

    internal void OnIdentityChanged(bool signedIn)
    {
        lock (_gate)
        {
            _authenticated = signedIn;
            _active = _direct = false;
            Array.Clear(_buckets);
            _generation++;
        }
    }

    internal SharingSnapshot Read(DateTimeOffset now)
    {
        long minute = now.ToUnixTimeSeconds() / 60;
        lock (_gate)
        {
            int sum = 0;
            foreach (var bucket in _buckets)
                if (bucket.Minute <= minute && minute - bucket.Minute < 60) sum += bucket.Count;
            return new SharingSnapshot(_authenticated, _active, _direct, sum, _generation);
        }
    }

    internal bool Enable(long generation, bool direct)
    {
        lock (_gate)
        {
            if (!_authenticated || generation != _generation || _active) return false;
            _direct = direct;
            _active = true;
            return true;
        }
    }

    internal void Pause()
    {
        lock (_gate)
        {
            _generation++;
            _active = _direct = false;
        }
    }

    internal void Record(DateTimeOffset now)
    {
        var minute = now.ToUnixTimeSeconds() / 60;
        lock (_gate)
        {
            if (!_active) return;
            ref var bucket = ref _buckets[(int)(minute % 60)];
            bucket = (minute, bucket.Minute == minute ? bucket.Count + 1 : 1);
        }
    }
}
