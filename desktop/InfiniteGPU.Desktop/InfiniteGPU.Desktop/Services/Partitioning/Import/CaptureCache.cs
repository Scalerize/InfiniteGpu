using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Compute.Hub;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal sealed record ValidatedExport(byte[] Graph, IReadOnlyDictionary<string, long[]>? Tokens = null,
    ProcessedText? Processor = null, PreparedMedia? Media = null)
{
    internal long Bytes => Graph.LongLength + (Tokens?.Values.Sum(words => words.LongLength * sizeof(long)) ?? 0)
        + (Media?.Tensors.Values.Sum(bytes => bytes.LongLength) ?? 0);
}

/// <summary>Process-local cache of verified graphs and run inputs, without credentials or external weight files.</summary>
internal sealed class CaptureCache(long capacity, TimeSpan lifetime, TimeProvider clock)
{
    internal static CaptureCache Shared { get; } = new(64L << 20, TimeSpan.FromMinutes(30), TimeProvider.System);

    private sealed record Entry(ValidatedExport Export, long Created);
    private sealed record Pending(long Limit)
    {
        internal TaskCompletionSource<ValidatedExport?> Ready { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly Dictionary<string, Entry> _graphs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Pending> _pending = new(StringComparer.Ordinal);
    private long _generation;
    private readonly Lock _sync = new();
    private long _bytes;

    internal static string Key(CheckpointSnapshot source, string account, string runtime, ReadOnlySpan<byte> options,
        ReadOnlySpan<byte> input = default)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(ReadOnlySpan<byte> bytes)
        {
            Span<byte> length = stackalloc byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(length, bytes.Length);
            hash.AppendData(length);
            hash.AppendData(bytes);
        }

        Add("InfiniteGPU.capture.v2"u8);
        Add(Encoding.UTF8.GetBytes(account));
        Add(Encoding.UTF8.GetBytes(runtime));
        Add(Encoding.UTF8.GetBytes(source.Location.Repository));
        Add(Encoding.UTF8.GetBytes(source.Location.Folder));
        Add(Encoding.UTF8.GetBytes(source.Revision));
        Add(Encoding.UTF8.GetBytes(source.Library));
        Add(Encoding.UTF8.GetBytes(source.Fingerprint()));
        Add(Encoding.UTF8.GetBytes(source.Processor?.Sha256 ?? ""));
        Add(options);
        Add(input);
        foreach (var shard in source.AllShards)
            Add(Encoding.UTF8.GetBytes(shard.Remote));
        foreach (var adapter in source.Adapters) Add(Encoding.UTF8.GetBytes(adapter.PinnedFile));
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    internal long Generation => Volatile.Read(ref _generation);

    // Resolve the revision and the full key before joining. Never run user code under the cache lock.
    internal async Task<ValidatedExport> GetOrCreateAsync(string key, long generation, long limit,
        Func<Task<ValidatedExport>> load, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            Pending pending;
            bool owner;
            lock (_sync)
            {
                if (generation != _generation) throw new OperationCanceledException("The capture session ended.");
                if (Find(key, long.MaxValue) is { } hit) return CheckSize(hit, limit);
                owner = !_pending.TryGetValue(key, out var current);
                pending = current ?? new Pending(limit);
                if (owner) _pending.Add(key, pending);
            }

            // Only a canceled owner or a stricter size budget should trigger another attempt.
            if (owner) await ProduceAsync(key, generation, pending, load, ct).ConfigureAwait(false);
            ValidatedExport? export;
            try
            {
                export = await pending.Ready.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (InvalidDataException) when (!owner && pending.Limit < limit)
            {
                continue;
            }
            if (export != null) return CheckSize(export, limit);
        }
    }

    private async Task ProduceAsync(string key, long generation, Pending pending,
        Func<Task<ValidatedExport>> load, CancellationToken ct)
    {
        ValidatedExport? export = null;
        Exception? error = null;
        try
        {
            export = CheckSize(await load().ConfigureAwait(false), pending.Limit);
        }
        catch (Exception ex) { error = ex; }

        lock (_sync)
        {
            if (generation != _generation) return; // Clear already canceled this generation.
            _pending.Remove(key);
            if (ct.IsCancellationRequested)
                pending.Ready.SetResult(null);
            else if (error != null)
                pending.Ready.SetException(error);
            else
            {
                Remember(key, export!);
                pending.Ready.SetResult(export);
            }
        }
    }

    private static ValidatedExport CheckSize(ValidatedExport export, long limit) =>
        export.Graph.LongLength > 0 && export.Graph.LongLength <= limit
            ? export : throw new InvalidDataException("The exported graph is empty or exceeds this request's size limit.");

    internal ValidatedExport? Find(string key, long limit)
    {
        lock (_sync)
        {
            if (!_graphs.TryGetValue(key, out var item)) return null;
            if (clock.GetElapsedTime(item.Created) >= lifetime)
            {
                Remove(key);
                return null;
            }
            return item.Export.Graph.Length <= limit ? item.Export : null;
        }
    }

    internal void Remember(string key, ValidatedExport export)
    {
        long length = export.Bytes;
        if (export.Graph.Length == 0 || length > capacity) return;
        lock (_sync)
        {
            Remove(key);
            while (_bytes > capacity - length || _graphs.Count >= 128)
                Remove(_graphs.MinBy(p => p.Value.Created).Key);
            _graphs.Add(key, new(export, clock.GetTimestamp()));
            _bytes += length;
        }
    }

    private void Remove(string key)
    {
        if (_graphs.Remove(key, out var old)) _bytes -= old.Export.Bytes;
    }

    internal void Clear()
    {
        lock (_sync)
        {
            _generation++;
            foreach (var claim in _pending.Values) claim.Ready.SetCanceled();
            _pending.Clear();
            _graphs.Clear();
            _bytes = 0;
        }
    }
}
