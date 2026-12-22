using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;
#if !ONNX_WORKER
using SessionLimits = InfiniteGPU.Desktop.Services.ExecutionSettings;
#endif

namespace InfiniteGPU.Desktop.Services.Inference;

#if ONNX_WORKER
// The isolated process receives only these four numeric bounds, never the host's configuration.
internal readonly record struct SessionLimits(int MaxArtifactMiB, int MaxInputMiB, int MaxSessionModelMiB, int SessionIdleSeconds);
#endif

/// <summary>
/// At most one native session, exclusively leased while running. The cache holds
/// neither input, output nor KV tensors. A disconnect invalidates in-flight leases.
/// </summary>
internal sealed class InferenceSessionCache : IDisposable
{
    private enum Device { Cpu, Gpu, Npu }
    private sealed record Entry(Guid TaskId, byte[] Hash, InferenceSession Session, long ReleasedAt,
        Device Requested, Device Created, bool Verified);

    private readonly SessionLimits _settings;
    private readonly Func<byte[], InferenceSession> _create;
    private readonly Func<byte[], InferenceSession>? _createGpu;
    private readonly Func<byte[], InferenceSession>? _createNpu;
    private readonly Func<InferenceSession, bool> _verifyGpu;
    private readonly Func<InferenceSession, bool>? _verifyNpu;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _sync = new();
    private readonly Timer _expiration;
    private readonly TimeSpan _timeout;
    private Entry? _idle;
    private long _generation;
    private bool _disposed;

    internal InferenceSessionCache(SessionLimits settings, Func<byte[], InferenceSession> create,
        Func<byte[], InferenceSession>? createGpu = null, Func<byte[], InferenceSession>? createNpu = null,
        Func<InferenceSession, bool>? verifyGpu = null, Func<InferenceSession, bool>? verifyNpu = null)
    {
        _settings = settings;
        _create = create;
        _createGpu = createGpu;
        _createNpu = createNpu;
        _verifyGpu = verifyGpu ?? (session => InferenceDevices.HasGpuPlacement(session));
        _verifyNpu = verifyNpu;
        _timeout = TimeSpan.FromSeconds(settings.SessionIdleSeconds);
        _expiration = new Timer(Expire);
    }

    internal async Task<OnnxInferenceResult> ExecuteAsync(byte[] model, IReadOnlyList<NamedOnnxValue> inputs,
        CancellationToken ct, Guid? taskId, bool allowGpu = false, byte[]? verifiedHash = null,
        bool allowNpu = false, bool requireAccelerator = false)
    {
        if (model is not { Length: > 0 } || model.Length > checked(_settings.MaxArtifactMiB * 1048576))
            throw new ArgumentException("Model is empty or exceeds local limits.", nameof(model));
        if (requireAccelerator && (allowNpu ? _createNpu == null : !allowGpu || _createGpu == null))
            throw new NotSupportedException("The reserved accelerator is unavailable.");

        long generation;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            generation = _generation;
        }
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        InferenceSession? session = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            bool reusable = taskId.HasValue && taskId != Guid.Empty && _timeout > TimeSpan.Zero &&
                            model.Length <= checked(_settings.MaxSessionModelMiB * 1048576);
            // Only a digest computed and verified against these exact bytes by the trusted
            // download path may be forwarded. Never use a remote expected hash directly.
            if (verifiedHash is { Length: not 32 })
                throw new ArgumentException("Expected a complete verified SHA-256 digest.", nameof(verifiedHash));
            byte[]? hash = reusable ? verifiedHash?.AsSpan().ToArray() ?? SHA256.HashData(model) : null;
            Entry? prior;
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                prior = _idle;
                _idle = null;
                _expiration.Change(Timeout.Infinite, Timeout.Infinite);
            }

            // A lease names one accelerator. Never substitute another billable device.
            var requested = allowNpu ? Device.Npu : allowGpu ? Device.Gpu : Device.Cpu;
            var created = requested switch
            {
                Device.Gpu when _createGpu != null => Device.Gpu,
                Device.Npu when _createNpu != null => Device.Npu,
                _ => Device.Cpu
            };
            bool? verified = null;
            if (prior is not null && hash is not null && prior.TaskId == taskId && prior.Requested == requested &&
                (!requireAccelerator || prior.Verified) &&
                hash.AsSpan().SequenceEqual(prior.Hash) && Stopwatch.GetElapsedTime(prior.ReleasedAt) < _timeout)
            {
                session = prior.Session;
                created = prior.Created;
                verified = prior.Verified;
            }
            else
                prior?.Session.Dispose();

            ct.ThrowIfCancellationRequested();
            int limit = checked(_settings.MaxInputMiB * 1048576);
            OnnxInferenceResult result;
            try
            {
                session ??= created switch
                {
                    Device.Npu => _createNpu!(model),
                    Device.Gpu => _createGpu!(model),
                    _ => _create(model)
                };
                ct.ThrowIfCancellationRequested();
                result = Run(session, inputs, limit, ct);
                verified ??= created switch
                {
                    Device.Npu => _verifyNpu?.Invoke(session) == true,
                    Device.Gpu => _verifyGpu(session),
                    _ => false
                };
            }
            catch (Exception error) when (!requireAccelerator && created != Device.Cpu &&
                !ct.IsCancellationRequested && InferenceDevices.IsDeviceError(error))
            {
                // Retry a failing accelerator stage once, after releasing its native resources.
                // The fallback result and subsequent cache hits are CPU results.
                session?.Dispose();
                session = null;
                created = Device.Cpu;
                verified = false;
                ct.ThrowIfCancellationRequested();
                session = _create(model);
                ct.ThrowIfCancellationRequested();
                result = Run(session, inputs, limit, ct);
            }
            ct.ThrowIfCancellationRequested();
            if (requireAccelerator && !verified.Value)
                throw new NotSupportedException("The graph could not be verified on the reserved accelerator.");
            if (hash is not null)
            {
                lock (_sync)
                {
                    if (!_disposed && _generation == generation)
                    {
                        _idle = new Entry(taskId!.Value, hash, session, Stopwatch.GetTimestamp(), requested, created, verified.Value);
                        _expiration.Change(_timeout, Timeout.InfiniteTimeSpan);
                        session = null;
                    }
                }
            }
            return verified.Value ? result with { Device = created == Device.Npu ? "npu" : "gpu" } : result;
        }
        catch (OnnxRuntimeException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        finally
        {
            session?.Dispose();
            _gate.Release();
        }
    }

    private static OnnxInferenceResult Run(InferenceSession session, IReadOnlyList<NamedOnnxValue> inputs,
        int remainingBytes, CancellationToken ct)
    {
        using var options = new RunOptions();
        using var registration = ct.Register(static state => ((RunOptions)state!).Terminate = true, options);
        using var pinned = new PinnedInferenceInputs(inputs);
        var start = Stopwatch.GetTimestamp();
        using var results = session.Run(pinned.Names, pinned.Values, session.OutputNames, options);
        double active = Stopwatch.GetElapsedTime(start).TotalSeconds;
        var outputs = new List<OnnxInferenceOutput>(results.Count);
        foreach (var output in results)
        {
            ct.ThrowIfCancellationRequested();
            var copied = InferenceTensors.Copy(output, remainingBytes);
            remainingBytes -= TensorCodec.Raw(copied.Data!, out _).Length;
            outputs.Add(copied);
        }
        return new(outputs) { ComputeSeconds = active };
    }

    private void Expire(object? state)
    {
        Entry expired;
        lock (_sync)
        {
            if (_disposed || _idle is null) return;
            var remaining = _timeout - Stopwatch.GetElapsedTime(_idle.ReleasedAt);
            if (remaining > TimeSpan.Zero)
            {
                _expiration.Change(remaining, Timeout.InfiniteTimeSpan);
                return;
            }
            expired = _idle;
            _idle = null;
        }
        expired.Session.Dispose();
    }

    internal void Release()
    {
        Entry? prior;
        lock (_sync)
        {
            _generation++;
            prior = _idle;
            _idle = null;
            if (!_disposed) _expiration.Change(Timeout.Infinite, Timeout.Infinite);
        }
        prior?.Session.Dispose();
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _expiration.Dispose();
        }
        Release();
    }
}
