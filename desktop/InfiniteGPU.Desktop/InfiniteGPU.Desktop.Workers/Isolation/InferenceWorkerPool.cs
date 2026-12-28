using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Desktop.Services.Isolation;

/// <summary>One exclusive process per task, device and hard quota. A different model always gets a new native session.</summary>
internal sealed class InferenceWorkerPool(ExecutionSettings settings) : IDisposable
{
    private sealed record Scope(Guid TaskId, string Hash, WorkerDevice Device, InferenceBudget Budget,
        DateTimeOffset? RegionExpiry);
    private sealed record Idle(Scope Scope, InferenceProcess Process, object Ticket);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _state = new();
    private Idle? _idle;
    private Timer? _timer;
    private InferenceProcess? _running;
    private long _generation;
    private bool _disposed;
    private int _starts, _reuses, _replacements;

    internal int Starts => Volatile.Read(ref _starts);
    internal int Reuses => Volatile.Read(ref _reuses);
    internal int Replacements => Volatile.Read(ref _replacements);
    internal int? ActiveId { get { lock (_state) return _running?.Id ?? _idle?.Process.Id; } }
    internal string? ActiveTempDirectory { get { lock (_state) return (_running ?? _idle?.Process)?.TempDirectory; } }
    internal long WorkingSet { get { lock (_state) return (_running ?? _idle?.Process)?.WorkingSet ?? 0; } }

    internal InferenceBudget Budget(long reservationBytes, bool accelerated)
    {
        const long mib = WindowsWorkerJob.MiB;
        if (reservationBytes < 0 || settings.MaxInputMiB is < 1 or > 2047 || settings.MaxArtifactMiB is < 1 or > 2047)
            throw new ArgumentOutOfRangeException(nameof(reservationBytes));
        long input = settings.MaxInputMiB * mib;
        long local = settings.MaxArtifactMiB * 3 * mib + 3 * input;
        long host = Math.Min(WindowsWorkerJob.HostCeiling(), settings.SharingMemoryBytes);
        long graph = Math.Min(reservationBytes > 0 ? Math.Min(local, reservationBytes) : local,
            OnnxMemory.GraphCapacity(host, accelerated));
        if (graph <= 0) throw new InsufficientMemoryException("Not enough local memory for the isolated ONNX runtime.");
        long committed = OnnxMemory.Committed(graph, accelerated);
        return new(graph, (int)Math.Min(input, graph), committed);
    }

    internal async Task<OnnxInferenceResult> ExecuteAsync(byte[] model, IReadOnlyList<NamedOnnxValue> inputs,
        Guid? taskId, byte[]? verifiedHash, WorkerDevice device, long reservationBytes, CancellationToken ct,
        RegionReuseDto? region = null)
    {
        ct.ThrowIfCancellationRequested();
        using var deadline = region != null ? CancellationTokenSource.CreateLinkedTokenSource(ct) : null;
        if (region != null)
        {
            var remaining = region.ExpiresAtUtc - DateTimeOffset.UtcNow;
            if (region.Scope == Guid.Empty || remaining <= TimeSpan.Zero || remaining > TimeSpan.FromMinutes(10))
                throw new InvalidOperationException("Invalid region session.");
            deadline!.CancelAfter(remaining);
            ct = deadline.Token;
        }
        InferenceBudget budget;
        if (device.Kind == DeviceKind.Automatic)
        {
            // Optional acceleration must not shrink a valid CPU graph's reservation.
            budget = Budget(reservationBytes, false);
            try
            {
                var accelerated = Budget(reservationBytes, true);
                if (accelerated.GraphBytes >= budget.GraphBytes) budget = accelerated;
                else device = WorkerDevice.Cpu with { Threads = device.Threads };
            }
            catch (InsufficientMemoryException) { device = WorkerDevice.Cpu with { Threads = device.Threads }; }
        }
        else budget = Budget(reservationBytes, device.Kind != DeviceKind.Cpu);
        if (model is not { Length: > 0 } || model.Length > settings.MaxArtifactMiB * WindowsWorkerJob.MiB)
            throw new ArgumentException("Model is empty or exceeds local limits.", nameof(model));
        if (model.Length * 2L > budget.GraphBytes)
            throw new InsufficientMemoryException("The model exceeds its reserved memory.");
        if (verifiedHash is { Length: not 32 })
            throw new ArgumentException("A verified SHA-256 digest is required.", nameof(verifiedHash));
        if (settings.TransferSeconds is < 1 or > 86400 || settings.SessionIdleSeconds is < 0 or > 600)
            throw new InvalidOperationException("Invalid local ONNX time limits.");

        long generation;
        lock (_state)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            generation = _generation;
        }
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        InferenceProcess? child = null;
        InferenceBudget? replacement = null;
        try
        {
            bool reusable = taskId.HasValue && taskId != Guid.Empty && settings.SessionIdleSeconds > 0 &&
                model.Length <= settings.MaxSessionModelMiB * WindowsWorkerJob.MiB;
            // A non-null digest comes from the trusted artifact verifier, never from a task's claimed hash.
            Scope? scope = reusable
                ? new(region?.Scope ?? taskId!.Value, Convert.ToHexString(verifiedHash ?? SHA256.HashData(model)),
                    device, budget, region?.ExpiresAtUtc) : null;
            InferenceProcess? previous = null;
            lock (_state)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (generation != _generation) throw new OperationCanceledException("The ONNX lease was released.");
                _timer?.Dispose();
                _timer = null;
                if (_idle is { } idle)
                {
                    _idle = null;
                    if (scope != null && idle.Scope.TaskId == scope.TaskId && idle.Scope.Device == device &&
                        idle.Scope.RegionExpiry == scope.RegionExpiry &&
                        (region == null || idle.Scope.Budget == budget && region.ExpiresAtUtc > DateTimeOffset.UtcNow) &&
                        idle.Scope.Budget.ProcessBytes == budget.ProcessBytes && !idle.Process.HasExited)
                    {
                        child = idle.Process;
                        if (idle.Scope == scope) Interlocked.Increment(ref _reuses);
                        else
                        {
                            replacement = budget;
                            Interlocked.Increment(ref _replacements);
                        }
                    }
                    else previous = idle.Process;
                }
            }

            // Profile deletion can wait on Windows. Do not hold the state lock during
            // this work or block an inventory update or cancellation on the UI thread.
            if (previous != null) await Task.Run(previous.Dispose).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            long started = Stopwatch.GetTimestamp();
            var limit = TimeSpan.FromSeconds(settings.TransferSeconds);
            OnnxInferenceResult result;
            while (true)
            {
                if (child == null)
                {
                    child = await Task.Run(() => new InferenceProcess(device, budget), ct).ConfigureAwait(false);
                    Interlocked.Increment(ref _starts);
                    ct.ThrowIfCancellationRequested();
                }
                lock (_state)
                {
                    if (_disposed || generation != _generation) throw new OperationCanceledException("The ONNX lease was released.");
                    _running = child;
                }
                try
                {
                    // Process creation and a possible ABI switch share a single
                    // monotonic deadline. Never reset it when the new child starts.
                    var remaining = limit - Stopwatch.GetElapsedTime(started);
                    if (remaining <= TimeSpan.Zero) throw new TimeoutException("Timed out starting ONNX inference.");
                    result = await child.ExecuteAsync(model, inputs, remaining, ct, replacement).ConfigureAwait(false);
                    break;
                }
                catch (RuntimeChangeException) when (replacement != null)
                {
                    // Exactly one fresh process, with the original device, Job budget and deadline.
                    // A change can only be signaled before Ready, never after execution starts.
                    lock (_state) _running = null;
                    await Task.Run(child.Dispose).ConfigureAwait(false);
                    child = null;
                    replacement = null;
                    ct.ThrowIfCancellationRequested();
                    if (Stopwatch.GetElapsedTime(started) >= limit)
                        throw new TimeoutException("Timed out changing ONNX runtime.");
                }
            }
            lock (_state)
            {
                _running = null;
                var idleFor = TimeSpan.FromSeconds(settings.SessionIdleSeconds);
                if (scope?.RegionExpiry is { } expires && expires - DateTimeOffset.UtcNow < idleFor)
                    idleFor = expires - DateTimeOffset.UtcNow;
                if (scope != null && idleFor > TimeSpan.Zero && !_disposed && generation == _generation && !child.HasExited)
                {
                    var ticket = new object();
                    _idle = new(scope, child, ticket);
                    _timer = new Timer(Expire, ticket, idleFor, Timeout.InfiniteTimeSpan);
                    child = null;
                }
            }
            return result;
        }
        finally
        {
            lock (_state) _running = null;
            try { child?.Dispose(); }
            finally { _gate.Release(); }
        }
    }

    private void Expire(object? ticket)
    {
        InferenceProcess? expired;
        lock (_state)
            expired = _idle != null && ReferenceEquals(ticket, _idle.Ticket) ? Detach() : null;
        Retire(expired);
    }

    internal void ReleaseRegion(Guid scope, DateTimeOffset expires)
    {
        InferenceProcess? idle;
        lock (_state)
            idle = _idle?.Scope is { } cached && cached.TaskId == scope && cached.RegionExpiry == expires ? Detach() : null;
        Retire(idle);
    }

    private static void Retire(InferenceProcess? expired)
    {
        try { expired?.Dispose(); }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException or TimeoutException or
            InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            System.Diagnostics.Trace.TraceError("Windows could not finish removing an expired inference AppContainer.");
        }
    }

    private InferenceProcess? Detach()
    {
        _timer?.Dispose();
        _timer = null;
        var old = _idle?.Process;
        _idle = null;
        return old;
    }

    internal void Release(bool cancelActive = false)
    {
        InferenceProcess? idle;
        lock (_state)
        {
            ++_generation;
            idle = Detach();
            if (cancelActive) _running?.Stop();
        }
        idle?.Dispose();
    }

    public void Dispose()
    {
        lock (_state) _disposed = true;
        Release(cancelActive: true);
    }
}
