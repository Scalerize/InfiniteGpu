using InfiniteGPU.ClientBridge;

namespace InfiniteGPU.MobileProvider;

/// <summary>One verified account. Activity and policy freshness are measured using a monotonic clock.</summary>
public sealed class PhoneSharingGuard : IAsyncDisposable
{
    internal static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan Refresh = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan Expiry = TimeSpan.FromSeconds(55);
    private readonly Lock _gate = new();
    private readonly TimeProvider _clock;
    private readonly string _account;
    private readonly Func<CancellationToken, Task<VerifiedIdentity?>> _verify;
    private readonly Action _suspend;
    private readonly Action _revoke;
    private readonly Action? _disabled;
    private readonly CancellationTokenSource _stop;
    private readonly SemaphoreSlim _resumed = new(0, 1);
    private readonly Task _loop;
    private IDisposable? _session;
    private bool _available;
    private bool _permitted;
    private long _lastCheck;
    private long _lastInput;
    private long _epoch;

    public PhoneSharingGuard(string account, VerifiedIdentity? initial, bool visible,
        Func<CancellationToken, Task<VerifiedIdentity?>> verify, Action suspend, Action revoke,
        CancellationToken lifetime, TimeProvider? clock = null, long? initialCheckStarted = null, Action? disabled = null)
    {
        _account = account;
        _clock = clock ?? TimeProvider.System;
        _verify = verify;
        _suspend = suspend;
        _revoke = revoke;
        _disabled = disabled;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        _available = visible;
        _permitted = initial?.Account == account && initial.PhoneSharingEnabled;
        _lastInput = _clock.GetTimestamp();
        _lastCheck = initialCheckStarted ?? _lastInput;
        _loop = ObserveAsync(_stop.Token);
    }

    public bool SharingAllowed
    {
        get
        {
            lock (_gate) return !_stop.IsCancellationRequested && _available && _permitted &&
                _clock.GetElapsedTime(_lastCheck) < Expiry;
        }
    }

    public bool Idle
    {
        get { lock (_gate) return _available && _clock.GetElapsedTime(_lastInput) >= IdleDelay; }
    }

    /// <summary>Apply a verified refusal on session restore or token reuse without waiting for the next poll.</summary>
    public void ObserveSession(SessionVerifier verifier, string token)
    {
        lock (_gate)
        {
            _stop.Token.ThrowIfCancellationRequested();
            if (_session != null) throw new InvalidOperationException("This guard already observes a session.");
            _session = verifier.ObservePhoneSharingVeto(_account, token, Disable);
        }
    }

    private void Disable()
    {
        lock (_gate)
        {
            if (_stop.IsCancellationRequested || _session == null) return;
            // An earlier periodic check may still return a positive answer.
            _epoch++;
            _permitted = false;
            _lastCheck = _clock.GetTimestamp();
        }
        _suspend();
        _disabled?.Invoke();
    }

    public void Interact()
    {
        bool interrupt;
        lock (_gate)
        {
            interrupt = _available && _clock.GetElapsedTime(_lastInput) >= IdleDelay;
            _lastInput = _clock.GetTimestamp();
        }
        if (interrupt) _suspend();
    }

    public void SetHostAvailable(bool visible)
    {
        lock (_gate)
        {
            if (_stop.IsCancellationRequested || _available == visible) return;
            _epoch++;
            _available = visible;
            _lastInput = _clock.GetTimestamp();
            _permitted = false;
            if (visible && _resumed.CurrentCount == 0) _resumed.Release();
        }
        if (!visible) _suspend();
    }

    private async Task ObserveAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                TimeSpan wait;
                lock (_gate)
                {
                    // The server can revoke sharing while the response is in transit.
                    // Count network time against the 45 s interval and the 55 s expiry.
                    var remaining = Refresh - _clock.GetElapsedTime(_lastCheck);
                    wait = !_available ? Timeout.InfiniteTimeSpan : remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
                }
                await _resumed.WaitAsync(wait, ct).ConfigureAwait(false);
                await RefreshAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    internal async Task RefreshAsync(CancellationToken ct)
    {
        long epoch;
        long started;
        lock (_gate)
        {
            if (!_available) return;
            epoch = _epoch;
            started = _clock.GetTimestamp();
        }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        VerifiedIdentity? identity;
        bool rejected;
        try
        {
            identity = await _verify(limit.Token).ConfigureAwait(false);
            rejected = identity?.Account != _account;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // A transient outage closes only the sharing gate. Keep the rest of the signed-in client usable.
            identity = null;
            rejected = false;
        }
        bool permitted;
        lock (_gate)
        {
            if (epoch != _epoch || _stop.IsCancellationRequested) return;
            _lastCheck = started;
            _permitted = permitted = !rejected && identity?.PhoneSharingEnabled == true;
        }
        if (!permitted) _suspend();
        if (rejected) _revoke();
        else if (identity is { PhoneSharingEnabled: false }) _disabled?.Invoke();
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        lock (_gate)
        {
            _session?.Dispose();
            _session = null;
        }
        await _loop.ConfigureAwait(false);
        _resumed.Dispose();
        _stop.Dispose();
    }
}
