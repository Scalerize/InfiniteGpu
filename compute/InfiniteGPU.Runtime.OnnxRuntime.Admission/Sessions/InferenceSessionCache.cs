using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;
using InfiniteGPU.Runtime;
using InfiniteGPU.Desktop.Services.Isolation;
using InfiniteGPU.Runtime.OnnxRuntime.Admission;

namespace InfiniteGPU.Desktop.Services.Inference;

// The isolated process receives only these four numeric bounds, never the host's configuration.
internal readonly record struct SessionLimits(int MaxArtifactMiB, int MaxInputMiB, int MaxSessionModelMiB, int SessionIdleSeconds) : IInferenceSessionLimits;

/// <summary>
/// At most one native session, exclusively leased while running. The cache holds
/// neither input, output nor KV tensors. A disconnect invalidates in-flight leases.
/// </summary>
internal sealed class InferenceSessionCache : IDisposable
{
    private sealed record Entry(Guid TaskId, byte[] Hash, InferenceLayout Layout, InferenceSession Session, long ReleasedAt,
        DeviceKind Requested, DeviceKind Created, bool Strict, bool Verified, RegionOutcome? Fallback,
        ResidentExecution Resident);

    private readonly IInferenceSessionLimits _settings;
    private readonly Func<byte[], InferenceSession> _create;
    internal delegate InferenceSession AcceleratorFactory(byte[] model, bool strict);
    private readonly AcceleratorFactory? _createGpu;
    private readonly AcceleratorFactory? _createNpu;
    private readonly Func<InferenceSession, bool> _verifyGpu;
    private readonly Func<InferenceSession, bool>? _verifyNpu;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _sync = new();
    private readonly Timer _expiration;
    private readonly TimeSpan _timeout;
    private Entry? _idle;
    private long _generation;
    private bool _disposed;

    internal InferenceSessionCache(IInferenceSessionLimits settings, Func<byte[], InferenceSession> create,
        AcceleratorFactory? createGpu = null, AcceleratorFactory? createNpu = null,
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

    private bool Matches(Entry entry, Guid? taskId, byte[] hash, IReadOnlyList<NamedOnnxValue> inputs,
        DeviceKind requested, bool strict) =>
        entry.TaskId == taskId && entry.Requested == requested && entry.Strict == strict &&
        hash.AsSpan().SequenceEqual(entry.Hash) && Stopwatch.GetElapsedTime(entry.ReleasedAt) < _timeout &&
        entry.Layout.Matches(inputs);

    // Just a cost hint. ExecuteAsync checks the cache key and the physical device again under the gate.
    internal ResidentExecution? Resident(Guid taskId, byte[] hash, IReadOnlyList<NamedOnnxValue> inputs,
        WorkerDevice target)
    {
        lock (_sync)
        {
            if (_disposed || _idle is not { Fallback: null } entry || entry.Created != target.Kind ||
                target.Kind != DeviceKind.Cpu && (!entry.Verified || !target.Required) ||
                !Matches(entry, taskId, hash, inputs, target.Kind, target.Required)) return null;
            return entry.Resident;
        }
    }

    internal async Task<OnnxInferenceResult> ExecuteAsync(byte[] model, IReadOnlyList<NamedOnnxValue> inputs,
        CancellationToken ct, Guid? taskId, bool allowGpu = false, byte[]? verifiedHash = null,
        bool allowNpu = false, bool requireAccelerator = false, InferenceTrace? trace = null)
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
            InferenceLayout? layout = null;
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
            var requested = allowNpu ? DeviceKind.Npu : allowGpu ? DeviceKind.Gpu : DeviceKind.Cpu;
            var created = requested switch
            {
                DeviceKind.Gpu when _createGpu != null => DeviceKind.Gpu,
                DeviceKind.Npu when _createNpu != null => DeviceKind.Npu,
                _ => DeviceKind.Cpu
            };
            if (trace == null)
            {
                trace = new();
                trace.Begin(new WorkerDevice(requested, requireAccelerator));
            }
            bool? verified = null;
            RegionOutcome? fallback = created != requested ? RegionOutcome.MissingProvider : null;
            // A permissive session can have verified accelerator I/O but still contain CPU partitions.
            if (prior is not null && hash is not null &&
                Matches(prior, taskId, hash, inputs, requested, requireAccelerator))
            {
                session = prior.Session;
                layout = prior.Layout;
                created = prior.Created;
                verified = requireAccelerator ? null : prior.Verified;
                fallback = prior.Fallback;
            }
            else
                prior?.Session.Dispose();

            ct.ThrowIfCancellationRequested();
            layout ??= new InferenceLayout(inputs);
            int limit = checked(_settings.MaxInputMiB * 1048576);
            if (fallback is { } reason) trace.RetryCpu(reason);
            OnnxInferenceResult result;
            long inputBytes, outputBytes;
            long sampleStart = 0;
            bool retained = session != null;
            try
            {
                trace.Compiling();
                session ??= created switch
                {
                    DeviceKind.Npu => _createNpu!(model, requireAccelerator),
                    DeviceKind.Gpu => _createGpu!(model, requireAccelerator),
                    _ => _create(model)
                };
                ct.ThrowIfCancellationRequested();
                trace.Verifying();
                verified ??= created switch
                {
                    DeviceKind.Npu => _verifyNpu?.Invoke(session) == true,
                    DeviceKind.Gpu => _verifyGpu(session),
                    _ => false
                };
                if (requireAccelerator && !verified.Value)
                    throw new NotSupportedException("The graph could not be verified on the reserved accelerator.");
                trace.Executing();
                if (retained) sampleStart = Stopwatch.GetTimestamp();
                result = Run(session, inputs, layout, limit, ct, out inputBytes, out outputBytes);
            }
            catch (Exception error) when (!requireAccelerator && created != DeviceKind.Cpu &&
                !ct.IsCancellationRequested && InferenceDevices.IsDeviceError(error))
            {
                // Retry a failing accelerator stage once, after releasing its native resources.
                // The fallback result and subsequent cache hits are CPU results.
                session?.Dispose();
                session = null;
                fallback = trace.RetryCpu();
                created = DeviceKind.Cpu;
                verified = false;
                sampleStart = 0;
                ct.ThrowIfCancellationRequested();
                session = _create(model);
                ct.ThrowIfCancellationRequested();
                trace.Executing();
                result = Run(session, inputs, layout, limit, ct, out inputBytes, out outputBytes);
            }
            ct.ThrowIfCancellationRequested();
            if (hash is not null)
            {
                lock (_sync)
                {
                    if (!_disposed && _generation == generation)
                    {
                        var resident = new ResidentExecution(created, 0, false);
                        if (sampleStart != 0 && prior != null && fallback == null)
                            resident = prior.Resident.Observe(Stopwatch.GetElapsedTime(sampleStart).TotalSeconds);
                        _idle = new Entry(taskId!.Value, hash, layout, session, Stopwatch.GetTimestamp(),
                            requested, created, requireAccelerator, verified.Value, fallback, resident);
                        _expiration.Change(_timeout, Timeout.InfiniteTimeSpan);
                        session = null;
                    }
                }
            }
            return trace.Finish(result, requireAccelerator && verified.Value, inputBytes, outputBytes);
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
        InferenceLayout layout, int remainingBytes, CancellationToken ct, out long inputBytes, out long outputBytes)
    {
        using var options = new RunOptions();
        using var registration = ct.Register(static state => ((RunOptions)state!).Terminate = true, options);
        using var pinned = new PinnedInferenceInputs(inputs, layout);
        inputBytes = pinned.Bytes;
        int limit = remainingBytes;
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
        outputBytes = limit - remainingBytes;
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
