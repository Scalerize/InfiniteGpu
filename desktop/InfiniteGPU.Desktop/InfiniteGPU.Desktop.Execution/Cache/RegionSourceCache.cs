using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Desktop.Services.Inference;

/// <summary>One provider session in RAM. No file names, access tokens or credentials survive a call.</summary>
internal sealed class RegionSourceCache(Action<Guid, DateTimeOffset>? release = null)
{
    private sealed record Owner(Guid Scope, DateTimeOffset Deadline, string Provider, Guid? Device);
    private sealed record FileEntry((bool Model, string Digest) Key, byte[] Bytes,
        Guid? OutputTask = null, string? OutputName = null);
    private readonly object _gate = new();
    private readonly Dictionary<(bool Model, string Digest), LinkedListNode<FileEntry>> _files = new();
    private readonly LinkedList<FileEntry> _recency = new();
    private Owner? _owner;
    private Timer? _timer;
    private object? _ticket;
    private long _bytes;
    private long _capacity;
    private RegionReleaseDto? _grant;
    private bool _executing;
    private bool _releasePending;

    internal long RetainedBytes { get { lock (_gate) return _bytes; } }

    // Called after the server has acknowledged the current lease. Scope and sizes come
    // from the server, never from a task's parameter JSON.
    internal Call Open(ExecutionRequestedDto payload, ExecutionSettings settings, CancellationTokenSource lease)
    {
        var work = payload.Subtask;
        if (payload.LeaseId == Guid.Empty || work.TaskId == Guid.Empty || work.Id == Guid.Empty ||
            string.IsNullOrEmpty(payload.ProviderUserId) || work.AssignedProviderId != payload.ProviderUserId ||
            work.TaskType != TaskType.Inference || work.Partition != null ||
            work.ExecutionSpec is not { RunMode: "inference", Compilation: null, Partition: null,
                SliceInputs: false, PortableProfile: null, RegionReuse: { } metadata } ||
            !metadata.ValidFor(work.TaskId, (long)settings.MaxArtifactMiB << 20, (long)settings.MaxInputMiB << 20))
            throw new InvalidDataException("Invalid region source lease.");

        var owner = new Owner(metadata.Scope, metadata.ExpiresAtUtc, payload.ProviderUserId, work.DeviceId);
        var reservation = payload.GraphBytes ?? work.ResourceRequirements?.RamBytes ?? 0;
        var spare = reservation > 0 ? settings.SharingMemoryBytes -
            OnnxMemory.Committed(reservation, work.ResourceRequirements?.ReservesAccelerator() == true) : 0;
        long capacity = settings.SessionIdleSeconds <= 0 ? 0 :
            Math.Max(0, Math.Min(Math.Min(32L << 20, (long)settings.MaxSessionModelMiB << 20),
                Math.Min(reservation / 16, spare)));
        lock (_gate)
        {
            lease.Token.ThrowIfCancellationRequested();
            var remaining = metadata.Remaining(DateTimeOffset.UtcNow);
            lease.CancelAfter(remaining);
            if (_owner != owner || _bytes > capacity) ClearLocked();
            RemoveOutputsExcept(metadata.PreviousOutputs?.TaskId);
            _owner = owner;
            _capacity = capacity;
            _grant = work.DeviceId is Guid id && id != Guid.Empty
                ? new(metadata.Scope, metadata.ExpiresAtUtc, payload.LeaseId, id, payload.ProviderUserId) : null;
            _executing = true;
            _releasePending = false;
            var ticket = new object();
            Arm(ticket, remaining);
            return new Call(this, ticket, metadata, work.TaskId, metadata.SourceSubtaskId, settings.SessionIdleSeconds);
        }
    }

    private void Arm(object ticket, TimeSpan duration)
    {
        _timer?.Dispose();
        _ticket = ticket;
        _timer = new Timer(Expire, ticket, duration, Timeout.InfiniteTimeSpan);
    }

    private void Expire(object? ticket)
    {
        lock (_gate)
            if (_ticket == ticket) ClearLocked();
    }

    internal void Clear()
    {
        lock (_gate) ClearLocked();
    }

    // Close may race a download or the SubmitResult acknowledgement. Never cancel
    // that transfer or touch state belonging to a newer lease on this device.
    internal bool Release(RegionReleaseDto notice)
    {
        lock (_gate)
        {
            if (notice == null || _grant != notice || _releasePending || notice.ExpiresAtUtc <= DateTimeOffset.UtcNow)
                return false;
            _releasePending = true;
            if (!_executing) RetireLocked(notice);
            return true;
        }
    }

    private void RetireLocked(RegionReleaseDto grant)
    {
        ClearLocked();
        release?.Invoke(grant.Scope, grant.ExpiresAtUtc);
    }

    private void ClearLocked()
    {
        _timer?.Dispose();
        _timer = null;
        _ticket = null;
        _owner = null;
        _grant = null;
        _releasePending = false;
        _executing = false;
        foreach (var file in _recency) CryptographicOperations.ZeroMemory(file.Bytes);
        _files.Clear();
        _recency.Clear();
        _bytes = 0;
    }

    private void VerifyActive(object ticket, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_ticket != ticket || _owner == null || _owner.Deadline <= DateTimeOffset.UtcNow)
            throw new OperationCanceledException("Region lease ended.");
    }

    private void RemoveOutputsExcept(Guid? keep)
    {
        for (var item = _recency.First; item != null;)
        {
            var next = item.Next;
            if (item.Value.OutputTask is { } task && task != keep) Evict(item);
            item = next;
        }
    }

    private void Evict(LinkedListNode<FileEntry> item)
    {
        _recency.Remove(item);
        _files.Remove(item.Value.Key);
        _bytes -= item.Value.Bytes.Length;
        CryptographicOperations.ZeroMemory(item.Value.Bytes);
    }

    private async Task<byte[]> ReadAsync(object ticket, Guid scope, bool model, string digest, long remaining,
        string reference, Func<string, CancellationToken, Task<byte[]>> download, CancellationToken ct,
        Guid? producer = null, string? outputName = null, Func<string, CancellationToken, Task>? authorize = null)
    {
        var key = (Model: model, Digest: digest.ToUpperInvariant());
        LinkedListNode<FileEntry>? retained = null;
        lock (_gate)
        {
            VerifyActive(ticket, ct);
            if (_files.TryGetValue(key, out var saved) &&
                saved.Value.OutputTask == producer && saved.Value.OutputName == outputName &&
                (producer == null || authorize != null))
            {
                if (saved.Value.Bytes.Length > remaining) throw new InvalidDataException("Region storage size mismatch.");
                retained = saved;
            }
        }
        byte[] data;
        if (retained != null)
        {
            // Revalidate the live lease, owner, storage version and deadline before
            // copying the tensor. Expiry or a disconnect during this call must win.
            if (producer != null) await authorize!(reference, ct).ConfigureAwait(false);
            lock (_gate)
            {
                VerifyActive(ticket, ct);
                if (retained.List != _recency) throw new OperationCanceledException("Region file was retired.");
                _recency.Remove(retained);
                _recency.AddLast(retained);
                // NPY decoding can take ownership of the buffer.
                data = (byte[])retained.Value.Bytes.Clone();
            }
        }
        else data = await download(reference, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (data.Length == 0 || data.Length > remaining || model && data.Length != remaining ||
            RegionSourceDigests.Compute(scope, data) != key.Digest)
            throw new InvalidDataException("Invalid region file size or digest.");
        lock (_gate)
        {
            VerifyActive(ticket, ct);
            if (retained == null && producer == null && data.Length <= _capacity && !_files.ContainsKey(key))
            {
                while (_files.Count >= RegionSourceDigests.MaximumSourceFiles || _bytes + data.Length > _capacity)
                    Evict(_recency.First!);
                _files.Add(key, _recency.AddLast(new FileEntry(key, (byte[])data.Clone())));
                _bytes += data.Length;
            }
        }
        return data;
    }

    internal sealed class Call(RegionSourceCache cache, object ticket, RegionReuseDto metadata,
        Guid task, Guid work, int idleSeconds)
    {
        private long _remaining = metadata.InputBytes;
        private int _index;

        internal Task<byte[]> ModelAsync(string reference, Func<string, CancellationToken, Task<byte[]>> download,
            CancellationToken ct)
        {
            if (!ArtifactReference.IsFor(reference, task, work, TaskUploadFileType.Model, "model", "onnx"))
                throw new InvalidDataException("Invalid region graph reference.");
            return cache.ReadAsync(ticket, metadata.Scope, true, metadata.Sources.Graph, metadata.GraphBytes,
                reference, download, ct);
        }

        internal async Task<byte[]> InputAsync(string name, string reference,
            Func<string, CancellationToken, Task<byte[]>> download, CancellationToken ct,
            Func<string, CancellationToken, Task>? authorize = null)
        {
            if (_index >= metadata.Sources.Inputs.Length ||
                !ArtifactReference.IsFor(reference, task, work, TaskUploadFileType.Input, name, "npy"))
                throw new InvalidDataException("Invalid region input reference.");
            var prior = metadata.PreviousOutputs;
            var output = prior == null ? null : Array.Find(prior.Outputs, reference => reference.Input == _index);
            var data = await cache.ReadAsync(ticket, metadata.Scope, false, metadata.Sources.Inputs[_index],
                _remaining, reference, download, ct, output == null ? null : prior!.TaskId, output?.Output, authorize)
                .ConfigureAwait(false);
            _remaining -= data.Length;
            _index++;
            return data;
        }

        internal void VerifyInputs()
        {
            if (_index != metadata.Sources.Inputs.Length || _remaining != 0)
                throw new InvalidDataException("Missing or incomplete region inputs.");
        }

        // An output must not evict model weights, enlarge the cache or extend a previous
        // output reference. A miss simply reads the confirmed file on the next grant.
        internal void RetainOutput(string name, string sha256, byte[] bytes)
        {
            if (metadata.PreviousOutputs != null || bytes.Length == 0) return;
            lock (cache._gate)
            {
                if (ticket != cache._ticket || !cache._executing || cache._releasePending ||
                    metadata.ExpiresAtUtc <= DateTimeOffset.UtcNow ||
                    cache._files.Count >= RegionSourceDigests.MaximumSourceFiles ||
                    bytes.Length > cache._capacity - cache._bytes) return;
                var key = (false, RegionSourceDigests.FromSha256(metadata.Scope, Convert.FromHexString(sha256)));
                if (cache._files.ContainsKey(key)) return;
                cache._files.Add(key, cache._recency.AddLast(new FileEntry(key, (byte[])bytes.Clone(), task, name)));
                cache._bytes += bytes.Length;
            }
        }

        internal void Complete()
        {
            lock (cache._gate)
            {
                if (ticket != cache._ticket) return;
                cache._executing = false;
                cache.RemoveOutputsExcept(task);
                if (cache._releasePending && cache._grant is { } grant)
                {
                    cache.RetireLocked(grant);
                    return;
                }
                var remaining = metadata.ExpiresAtUtc - DateTimeOffset.UtcNow;
                var idle = TimeSpan.FromSeconds(idleSeconds);
                if (remaining <= TimeSpan.Zero || idle <= TimeSpan.Zero) cache.ClearLocked();
                else cache.Arm(new object(), remaining < idle ? remaining : idle);
            }
        }
    }
}
