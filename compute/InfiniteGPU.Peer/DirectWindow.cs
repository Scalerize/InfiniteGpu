namespace InfiniteGPU.Peer;

/// <summary>One opt-in transfer. Wall time also advances when a suspended host stops running its timers.</summary>
public sealed class DirectWindow
{
    private readonly Func<bool> _enabled;
    private readonly CancellationToken _lifetime;
    private readonly TimeProvider _clock;
    private readonly DateTimeOffset _until;
    private int _closed;

    public DirectWindow(Func<bool> enabled, CancellationToken lifetime, TimeSpan duration,
        DateTimeOffset? expiresAt = null, TimeProvider? clock = null)
    {
        _enabled = enabled;
        _lifetime = lifetime;
        _clock = clock ?? TimeProvider.System;
        var deadline = _clock.GetUtcNow() + duration;
        _until = expiresAt is { } expiry && expiry < deadline ? expiry : deadline;
    }

    private bool Current => !_lifetime.IsCancellationRequested && _clock.GetUtcNow() < _until;

    public bool IsOpen()
    {
        if (Volatile.Read(ref _closed) != 0) return false;
        if (Current && _enabled() && Current) return Volatile.Read(ref _closed) == 0;
        Interlocked.Exchange(ref _closed, 1);
        return false;
    }
}
