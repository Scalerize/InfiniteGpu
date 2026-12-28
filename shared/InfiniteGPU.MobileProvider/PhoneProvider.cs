using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.ClientBridge;

namespace InfiniteGPU.MobileProvider;

/// <summary>Local policy is scoped to one verified account. Persist limits, never permission to start.</summary>
public interface IPhonePolicy
{
    PhoneResources Sample();
    void SetReady(bool ready);
    void SetDirect(bool requested);
    Task<ShareSettings?> ReadAsync(CancellationToken ct);
    Task WriteAsync(ShareSettings settings, CancellationToken ct);
    Task StartAsync(ShareSettings settings, CancellationToken ct);
    void Stop();
}

public sealed class PhoneProvider : IAsyncDisposable
{
    public static Task<bool> IsAvailableAsync(CancellationToken ct) => PortableExecution.Available.Value.WaitAsync(ct);

    private readonly IPhonePolicy _policy;
    private readonly IRegionWorker _worker;
    private readonly CancellationToken _account;
    private readonly SemaphoreSlim _transition = new(1, 1);
    private readonly Lock _gate = new();
    private readonly Queue<DateTimeOffset> _completed = new();
    private long _generation = RandomNumberGenerator.GetInt32(1, int.MaxValue);
    private ShareSettings? _limits;
    private CancellationTokenSource? _enabled;
    private CancellationTokenSource? _connection;
    private Task? _loop;
    private bool _connected;
    private bool _disposed;
    private TaskCompletionSource? _hidden;
    private long _lastInterruption;

    internal TransferMetrics Transfers { get; }

    internal PhoneProvider(IPhonePolicy policy, IRegionWorker worker, CancellationToken account,
        TransferMetrics? transfers = null)
    {
        _policy = policy;
        _worker = worker;
        _account = account;
        Transfers = transfers ?? new();
    }

    internal static async Task<PhoneProvider> CreateAsync(Uri endpoint, string account, string device, string credential,
        IPhonePolicy policy, IKernelHost kernel, CancellationToken accountLifetime, CancellationToken ct)
    {
        string storage = StorageHost(endpoint);
        var transfers = new TransferMetrics();
        var worker = new RegionWorker(endpoint, storage, account, device, credential, policy.Sample, kernel,
            transfers: transfers);
        var instance = new PhoneProvider(policy, worker, accountLifetime, transfers);
        if (await policy.ReadAsync(ct).ConfigureAwait(false) is { } saved)
        {
            try { PhoneResources.Validate(saved); instance._limits = saved; }
            catch (BridgeException) { /* Stale preferences cannot authorize a future connection. */ }
        }
        return instance;
    }

    public static string StorageHost(Uri endpoint)
    {
        if (endpoint.OriginalString == ClientEndpoint.DesktopOrigin) return "infinitegpu.blob.core.windows.net";
        _ = ClientEndpoint.Resolve("Isolated", endpoint.OriginalString);
        return "storage." + endpoint.IdnHost;
    }

    public JsonElement Read() => JsonSerializer.SerializeToElement(Status(), ProviderJson.Default.PhoneSharingStatus);

    public async Task<JsonElement> ChangeAsync(ShareRequest request, CancellationToken ct)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, _account);
        var token = lifetime.Token;
        await _transition.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var prior = Status();
            request.Validate(prior.Generation, prior.Capacity.RamGiB, prior.Capacity.CacheGiB, prior.Capacity.Threads);
            if (request.Enabled && !prior.SharingAllowed) throw new BridgeException(BridgeError.Unsupported);
            if (request.Preferences is { } settings)
            {
                PhoneResources.Validate(settings);
                if (request.Enabled && !await IsAvailableAsync(token).ConfigureAwait(false))
                    throw new BridgeException(BridgeError.Unsupported);
                if (request.Enabled && !prior.Enabled) await _policy.StartAsync(settings, token).ConfigureAwait(false);
                if (request.Enabled && !_policy.Sample().SharingAllowed) throw new BridgeException(BridgeError.Unsupported);
                token.ThrowIfCancellationRequested();
                await _policy.WriteAsync(settings, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (request.Enabled && (!prior.Enabled || prior.Direct != settings.Direct))
                    _policy.SetDirect(settings.Direct);
            }
            token.ThrowIfCancellationRequested();
            // An additional permission or a larger allowance may wait for a clean registration boundary.
            // A revocation or a smaller resource ceiling always wins immediately.
            bool retain;
            lock (_gate)
            {
                retain = request.Enabled && _enabled != null && _limits is { } previous &&
                    request.Preferences is { } next && (!previous.Direct || next.Direct) &&
                    (!previous.Accelerators || next.Accelerators) && next.RamGiB >= previous.RamGiB &&
                    next.CacheGiB >= previous.CacheGiB && next.Threads >= previous.Threads &&
                    next.MinimumGrossHourly <= previous.MinimumGrossHourly;
                if (retain) { _limits = request.Preferences; _generation++; }
            }
            if (retain) return Read();
            await StopAsync().ConfigureAwait(false);
            lock (_gate)
            {
                _generation++;
                _limits = request.Preferences ?? _limits;
                if (request.Enabled)
                {
                    token.ThrowIfCancellationRequested();
                    var source = _enabled = CancellationTokenSource.CreateLinkedTokenSource(_account);
                    _loop = Task.Run(() => RunAsync(source.Token));
                }
            }
            return Read();
        }
        finally
        {
            // A failed activation must never leave a visible service without a provider.
            if (_enabled == null) _policy.Stop();
            _transition.Release();
        }
    }

    /// <summary>Android notification stop has priority over changes in progress. No WebView round trip.</summary>
    public async Task StopSharingAsync()
    {
        Suspend();
        await _transition.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_enabled != null)
            {
                lock (_gate) _generation++;
                await StopAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _policy.Stop();
            _transition.Release();
        }
    }

    public void SetHostAvailable(bool visible)
    {
        lock (_gate)
        {
            if (visible)
            {
                _hidden?.TrySetResult();
                _hidden = null;
                return;
            }
            _hidden ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            Suspend();
        }
    }

    private Task WaitForHostAsync(CancellationToken ct)
    {
        lock (_gate) return _hidden?.Task.WaitAsync(ct) ?? Task.CompletedTask;
    }

    /// <summary>Stop this connection immediately. A later connection must re-check the full policy.</summary>
    public void Suspend()
    {
        lock (_gate)
        {
            _connected = false;
            if (_connection != null) _ = _connection.CancelAsync();
            _lastInterruption++;
            _policy.SetReady(false);
        }
    }

    internal PhoneSharingStatus Status()
    {
        var current = _policy.Sample();
        var cap = current.Capacity;
        lock (_gate)
        {
            bool authenticated = !_disposed && !_account.IsCancellationRequested;
            bool enabled = authenticated && _enabled != null;
            bool connected = enabled && current.SharingAllowed && _connected && current.Suspension == null;
            var settings = _limits ?? new ShareSettings(2, 1, 1, true, true, 0, 2);
            while (_completed.TryPeek(out var time) && time < DateTimeOffset.UtcNow.AddHours(-1))
                _completed.Dequeue();
            return new(authenticated, enabled, connected, _completed.Count, _generation, _limits == null, cap,
                Math.Clamp(settings.RamGiB, 1, Math.Max(1, cap.RamGiB)),
                Math.Clamp(settings.CacheGiB, 1, Math.Max(1, cap.CacheGiB)),
                Math.Clamp(settings.Threads, 1, cap.Threads),
                settings.Direct, settings.Accelerators, settings.MinimumGrossHourly, enabled && current.SharingAllowed ? current.Suspension : null,
                authenticated && current.SharingAllowed);
        }
    }

    private ShareSettings CurrentLimits()
    {
        lock (_gate) return _limits ?? throw new InvalidOperationException("Sharing is disabled.");
    }

    private async Task RunAsync(CancellationToken ct)
    {
        // Keep this watchdog independent of network backoff and slow capacity reports.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var watchdog = ObserveAsync(stop.Token);
        try { await ConnectAsync(ct).ConfigureAwait(false); }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            try { await watchdog.ConfigureAwait(false); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            _policy.SetReady(false);
        }
    }

    private async Task ObserveAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        do
        {
            await WaitForHostAsync(ct).ConfigureAwait(false);
            long epoch;
            lock (_gate) epoch = _lastInterruption;
            var sample = _policy.Sample();
            lock (_gate)
            {
                if (epoch != _lastInterruption || _hidden != null || _enabled == null || ct.IsCancellationRequested) continue;
                if (!sample.SharingAllowed || sample.Suspension != null) Suspend();
                else _policy.SetReady(_connected);
            }
        }
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
    }

    private async Task ConnectAsync(CancellationToken ct)
    {
        var delay = TimeSpan.FromSeconds(2);
        while (!ct.IsCancellationRequested)
        {
            await WaitForHostAsync(ct).ConfigureAwait(false);
            using var connection = CancellationTokenSource.CreateLinkedTokenSource(ct);
            lock (_gate) _connection = connection;
            try
            {
                if (_policy.Sample() is { SharingAllowed: true, Suspension: null })
                {
                    await _worker.RunAsync(CurrentLimits, Connected, Completed, connection.Token).ConfigureAwait(false);
                }
                else delay = TimeSpan.FromSeconds(2);
            }
            catch (OperationCanceledException) when (connection.IsCancellationRequested) { delay = TimeSpan.FromSeconds(2); }
            catch (Exception)
            {
                // Transport errors can contain signed URLs. Never propagate them through the bridge.
                delay = TimeSpan.FromSeconds(Math.Min(60, delay.TotalSeconds * 2));
            }
            finally
            {
                lock (_gate)
                {
                    _connected = false;
                    _connection = null;
                    _policy.SetReady(false);
                }
            }
            await Task.Delay(delay, ct).ConfigureAwait(false);

            void Connected()
            {
                lock (_gate)
                {
                    if (connection.IsCancellationRequested || _hidden != null || _enabled == null ||
                        !ReferenceEquals(_connection, connection)) return;
                    _connected = true;
                    _policy.SetReady(true);
                }
                delay = TimeSpan.FromSeconds(2);
            }
            void Completed()
            {
                lock (_gate) _completed.Enqueue(DateTimeOffset.UtcNow);
            }
        }
    }

    private async Task StopAsync()
    {
        CancellationTokenSource? stop;
        Task? loop;
        lock (_gate)
        {
            stop = _enabled;
            loop = _loop;
            _enabled = null;
            _loop = null;
            _connected = false;
            _policy.SetReady(false);
        }
        if (stop == null) return;
        try
        {
            await stop.CancelAsync().ConfigureAwait(false);
            if (loop != null) await loop.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally { stop.Dispose(); }
    }

    public async ValueTask DisposeAsync()
    {
        await _transition.WaitAsync().ConfigureAwait(false);
        try
        {
            _disposed = true;
            await StopAsync().ConfigureAwait(false);
        }
        finally { _policy.Stop(); _transition.Release(); }
    }
}
