using System;
using System.Threading;
using System.Threading.Tasks;

namespace InfiniteGPU.Desktop.Services;

internal readonly record struct SharingSnapshot(bool SignedIn, bool Enabled, bool Direct, int LastHour, long Generation);

/// <summary>Permission belongs to one signed-in desktop session. A stale dialog cannot enable another account.</summary>
internal sealed class SharingSession
{
    private readonly object _gate = new();
    private readonly TaskCompletionSource _firstIdentity = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly (long Minute, int Count)[] _buckets = new (long, int)[60];
    private long _generation;
    private bool _authenticated;
    private bool _active;
    private bool _direct;

    internal bool IdentityReceived => _firstIdentity.Task.IsCompleted;

    // The WebView sends even a signed-out identity. Do not decide while a verified account's
    // preference is still being restored, or while the user is saving a change.
    internal async Task<bool> KeepInTrayAsync(SemaphoreSlim transition, CancellationToken token,
        TimeSpan? startupTimeout = null)
    {
        try
        {
            await _firstIdentity.Task.WaitAsync(startupTimeout ?? TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
        }
        catch (TimeoutException) { return false; }

        await transition.WaitAsync(token).ConfigureAwait(false);
        try { lock (_gate) return _active; }
        finally { transition.Release(); }
    }

    internal void OnIdentityChanged(bool signedIn)
    {
        lock (_gate)
        {
            _authenticated = signedIn;
            _active = _direct = false;
            Array.Clear(_buckets);
            _generation++;
            _firstIdentity.TrySetResult();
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

    internal bool Accepts(bool personal)
    {
        lock (_gate) return _authenticated && (personal || _active);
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
            if (!_authenticated) return;
            ref var bucket = ref _buckets[(int)(minute % 60)];
            bucket = (minute, bucket.Minute == minute ? bucket.Count + 1 : 1);
        }
    }
}
