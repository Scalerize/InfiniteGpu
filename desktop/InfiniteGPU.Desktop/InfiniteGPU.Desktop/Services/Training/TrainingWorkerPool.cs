using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Training;

namespace InfiniteGPU.Desktop.Services.Training;

/// <summary>
/// Keeps at most one idle native process per desktop. Matching requires the same task, training graph and
/// entire dataset. A concurrent assignment never waits for the cached process or shares its native session.
/// </summary>
internal sealed class TrainingWorkerPool(TimeSpan idleTime, long modelByteLimit, TimeSpan? transferTimeout = null,
    long artifactByteLimit = 0, Func<long>? memoryLimit = null) : IDisposable
{
    internal long ArtifactByteLimit { get; } = artifactByteLimit > 0 ? Math.Min(artifactByteLimit, Array.MaxLength) : Array.MaxLength;
    private readonly TimeSpan _idleTime = idleTime;
    private readonly long _modelByteLimit = modelByteLimit;
    private readonly TimeSpan? _transferTimeout = transferTimeout;
    private readonly object _gate = new();
    private TrainingProcess? _idle;
    private CancellationTokenSource? _session;
    private Timer? _timer;
    private object? _expiration;
    private DateTime _idleSinceUtc;
    private (Guid Task, string Graph, string Workload) _scope;
    private long _generation;
    private bool _disposed;
    private int _starts, _reuses, _expirations;
    private int _trainers, _reducers, _steps;

    internal int ProcessStarts => Volatile.Read(ref _starts);
    internal int SessionReuses => Volatile.Read(ref _reuses);
    internal int Expirations => Volatile.Read(ref _expirations);
    internal (int Trainers, int Reducers, int Steps) Completed =>
        (Volatile.Read(ref _trainers), Volatile.Read(ref _reducers), Volatile.Read(ref _steps));

    internal static async Task<TrainingCheckpoint> RunAsync(TrainingWorkerPool? pool, TrainingInputs payload,
        TrainingJob job, long modelBytes, Func<int, CancellationToken, Task>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (pool is not null)
            return await pool.ExecuteAsync(payload, job, modelBytes, progress, token).ConfigureAwait(false);

        using var child = new TrainingProcess();
        return await child.ExecuteAsync(payload.Request(job, false, null), payload, progress, token).ConfigureAwait(false);
    }

    private async Task<TrainingCheckpoint> ExecuteAsync(TrainingInputs payload, TrainingJob job, long modelBytes,
        Func<int, CancellationToken, Task>? progress, CancellationToken cancellationToken)
    {
        var task = job.Round.TaskId.GetValueOrDefault();
        var scope = (task, job.GraphSha256, job.WorkloadSha256);
        bool cacheable = task != Guid.Empty && _idleTime > TimeSpan.Zero && modelBytes <= _modelByteLimit;
        bool keepAlive = cacheable && !((job.ShardIndex == -1 || job.Step != null) && job.Round.IsFinal);
        TrainingProcess? child, stale = null;
        CancellationTokenSource session, lifetime;
        long generation;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            child = TakeIdle();
            // The timer may have been delayed by system sleep. Never lend an expired profile.
            var elapsed = DateTime.UtcNow - _idleSinceUtc;
            if (!cacheable || _scope != scope || child is not null &&
                (child.HasExited || elapsed < TimeSpan.Zero || elapsed >= _idleTime))
            {
                stale = child;
                child = null;
                _scope = scope;
                ++_generation;
            }
            generation = _generation;
            session = _session ??= new CancellationTokenSource();
            lifetime = CancellationTokenSource.CreateLinkedTokenSource(session.Token, cancellationToken);
        }

        using var activeLease = lifetime;
        try
        {
            stale?.Dispose();
            var token = lifetime.Token;
            token.ThrowIfCancellationRequested();
            if (child is null)
            {
                child = new TrainingProcess(_transferTimeout, memoryLimit?.Invoke() ?? long.MaxValue);
                Interlocked.Increment(ref _starts);
            }

            var request = payload.Request(job, keepAlive, child.CachedBaseSha256);
            var result = await child.ExecuteAsync(request, payload, progress, token).ConfigureAwait(false);
            if (child.SessionReused) Interlocked.Increment(ref _reuses);
            if (job.Step != null) Interlocked.Increment(ref _steps);
            else if (job.ShardIndex == -1) Interlocked.Increment(ref _reducers);
            else Interlocked.Increment(ref _trainers);
            lock (_gate)
            {
                if (_disposed || _session != session || token.IsCancellationRequested)
                    throw new OperationCanceledException(token);
                if (keepAlive && generation == _generation && _idle is null && !child.HasExited)
                {
                    // A previously queued timer must not evict this checkout of the same process.
                    _idleSinceUtc = DateTime.UtcNow;
                    _expiration = new object();
                    _timer = new Timer(Expire, _expiration, _idleTime, Timeout.InfiniteTimeSpan);
                    _idle = child;
                    child = null;
                }
            }
            return result;
        }
        finally { child?.Dispose(); }
    }

    private void Expire(object? state)
    {
        TrainingProcess? child;
        lock (_gate)
        {
            if (!ReferenceEquals(_expiration, state)) return;
            child = TakeIdle();
        }
        try
        {
            child?.Dispose();
            Interlocked.Increment(ref _expirations);
        }
        catch (Exception error)
        {
            // A timer callback cannot surface an error to its caller. Never log paths or task data.
            Trace.TraceError("Training profile cleanup failed ({0}).", error.GetType().Name);
        }
    }

    // Only the owner of the detached process may dispose it. Windows profile cleanup can be slow.
    private TrainingProcess? TakeIdle()
    {
        _timer?.Dispose();
        _timer = null;
        _expiration = null;
        var child = _idle;
        _idle = null;
        return child;
    }

    internal void Release() => Release(dispose: false);
    public void Dispose() => Release(dispose: true);

    private void Release(bool dispose)
    {
        CancellationTokenSource? session;
        TrainingProcess? cached;
        lock (_gate)
        {
            _disposed |= dispose;
            ++_generation;
            session = _session;
            _session = null;
            cached = TakeIdle();
        }

        // Releasing the logged-in provider session is different from evicting an idle model.
        // Cancel active single-use workers too, without invoking callbacks under the pool lock.
        try { session?.Cancel(); }
        finally
        {
            session?.Dispose();
            cached?.Dispose();
        }
    }
}
