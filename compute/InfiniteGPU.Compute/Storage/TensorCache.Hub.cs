using System.Buffers;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Storage;

public sealed partial class TensorCache
{
    private static string ModelKey(HubRevision revision) => ModelKey(revision.Repository, revision.Commit);

    public async Task<HubManifest> ManifestAsync(HubClient client, HubRevision revision, StageDefinition definition,
        CancellationToken ct)
    {
        // The layout is immutable at a pinned commit. Reusing the header eliminates two remote
        // round trips per shard, including on machines that have already stored every weight.
        revision.Validate();
        definition.Config.Validate();
        definition.Layers.Validate(revision.Config.NumHiddenLayers);
        string prefix = ModelKey(revision);
        string key = $"{prefix}-{definition.Layers.Start}-{definition.Layers.Count}-{(definition.Workload.ReturnToEmbedding ? 1 : 0)}";
        var path = Path.Combine(_directory, key + ".layout");
        var existing = new FileInfo(path);
        if (existing.Exists && existing.Length is > 32 and <= 33554432 && (existing.Attributes & FileAttributes.ReparsePoint) == 0)
        {
            var file = await File.ReadAllBytesAsync(path, ct);
            if (SHA256.HashData(file.AsSpan(32)).AsSpan().SequenceEqual(file.AsSpan(0, 32)))
            {
                try
                {
                    if (JsonSerializer.Deserialize<HubWeight[]>(file.AsSpan(32)) is { Length: > 0 } entries)
                    {
                        existing.LastWriteTimeUtc = DateTime.UtcNow;
                        return new(revision, definition, entries);
                    }
                }
                catch (JsonException) { /* Refetch metadata without discarding valid tensor content. */ }
            }
        }
        var manifest = await client.ReadManifestAsync(revision, definition, ct);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(manifest.Weights);
        if (bytes.Length < 33554400)
        {
            await using (var stream = new FileStream(path + ".partial", FileMode.Create, FileAccess.Write, FileShare.None,
                65536, FileOptions.Asynchronous))
            {
                await stream.WriteAsync(SHA256.HashData(bytes), ct);
                await stream.WriteAsync(bytes, ct);
            }
            File.Move(path + ".partial", path, true);
            // Metadata has its own small LRU so layout changes cannot grow the cache indefinitely.
            long headerBytes = 0;
            foreach (var old in new DirectoryInfo(_directory).EnumerateFiles("*.layout")
                         .Where(f => (f.Attributes & FileAttributes.ReparsePoint) == 0 && f.Name.Length > 64 &&
                             WeightDescriptor.ValidKey(f.Name[..64])).OrderByDescending(f => f.LastWriteTimeUtc))
                if ((headerBytes += old.Length) > 64L * 1024 * 1024) old.Delete();
        }
        return manifest;
    }

    /// <summary>
    /// Fetch adjacent missing ranges in one HTTP response. Stream through a fixed-size buffer and
    /// keep one verified copy of each tensor across layouts, revisions, inference and training.
    /// Progress counts verified cache hits and bytes written once, coalesced across all connections.
    /// </summary>
    public async Task<HubTransfer> FetchAsync(HubClient client, HubManifest manifest, long memoryBytes,
        CancellationToken ct, int connections = 3, Action<long>? progress = null, bool cachedOnly = false,
        bool recordProvider = false)
    {
        if (connections is < 1 or > 8) throw new ArgumentOutOfRangeException(nameof(connections));
        manifest.Revision.Validate();
        manifest.Stage.Validate(memoryBytes);
        var shapes = WeightLayout.ForStage(manifest.Stage.Config.Shape, manifest.Stage.Layers,
            manifest.Stage.Workload.ReturnToEmbedding).ToDictionary(x => x.Name, StringComparer.Ordinal);
        long total = 0;
        foreach (var item in manifest.Weights)
        {
            var slice = item.Slice;
            if (!shapes.Remove(slice.Name, out var shape) || slice.Offset < 8 ||
                checked(slice.Offset + slice.Length) > item.FileBytes || !SafeTensorArchive.IsShardName(slice.File))
                throw new InvalidDataException("Invalid remote tensor layout.");
            slice.Validate(shape);
            total = checked(total + slice.Length);
        }
        if (shapes.Count != 0 || total > _limit) throw new IOException("Incomplete manifest or insufficient weight cache.");

        var acquired = new HubProgress(total, progress);
        acquired.Report(0, force: true);
        var model = ModelKey(manifest.Revision);
        var indexPath = Path.Combine(_directory, model + ".index");
        var hashes = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var index = new FileInfo(indexPath);
        if (index.Exists && index.Length is > 0 and <= 16_777_216 && (index.Attributes & FileAttributes.ReparsePoint) == 0)
        {
            try
            {
                var entries = JsonSerializer.Deserialize<Dictionary<string, string>>(await File.ReadAllBytesAsync(indexPath, ct));
                if (entries != null)
                    foreach (var pair in entries)
                        if (pair.Key.Length <= 1024 && WeightDescriptor.ValidKey(pair.Value)) hashes[pair.Key] = pair.Value;
            }
            catch (JsonException) { /* An incomplete index is a cache miss. */ }
        }
        _mapped.Clear();
        var needed = new HashSet<string>(StringComparer.Ordinal);
        var pending = new List<HubWeight>();
        foreach (var item in manifest.Weights)
        {
            ct.ThrowIfCancellationRequested();
            var slice = item.Slice;
            if (hashes.TryGetValue(slice.Name, out var digest))
            {
                var file = new FileInfo(TensorPath(digest));
                if (file.Exists && (file.Attributes & FileAttributes.ReparsePoint) == 0 && file.Length == slice.Length &&
                    (needed.Contains(digest) || await VerifyAsync(file.FullName, digest, ct)))
                {
                    needed.Add(digest);
                    file.LastWriteTimeUtc = DateTime.UtcNow;
                    acquired.Report(slice.Length);
                    continue;
                }
                hashes.TryRemove(slice.Name, out _);
                if (file.Exists && !needed.Contains(digest)) file.Delete();
            }
            pending.Add(item);
        }

        // The lifetime lock on this cache excludes other processes. Unfinished drafts left after
        // a killed downloader have no trusted digest and must not consume space on the next attempt.
        foreach (var draft in new DirectoryInfo(_directory).EnumerateFiles("*.incoming"))
            if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(draft.Name), "N", out _) &&
                (draft.Attributes & FileAttributes.ReparsePoint) == 0) draft.Delete();

        long missing = pending.Sum(x => x.Slice.Length);
        if (cachedOnly && missing > 0) throw new InvalidDataException("Missing weights in cache-only mode.");
        var onDisk = Files().OrderBy(f => f.LastWriteTimeUtc).ToArray();
        long used = checked(onDisk.Sum(f => f.Length) + missing);
        foreach (var file in onDisk)
        {
            if (used <= _limit) break;
            if (needed.Contains(Path.GetFileNameWithoutExtension(file.Name))) continue;
            used -= file.Length;
            file.Delete();
        }
        if (new DriveInfo(Path.GetPathRoot(_directory)!).AvailableFreeSpace < missing)
            throw new IOException("Insufficient free disk capacity on provider.");

        var ranges = new List<List<HubWeight>>();
        foreach (var item in pending)
        {
            var previous = ranges.Count == 0 ? null : ranges[^1][^1].Slice;
            if (previous == null || item.Slice.File != previous.File || item.Slice.Offset != previous.Offset + previous.Length ||
                item.Slice.Offset + item.Slice.Length - ranges[^1][0].Slice.Offset > 128L * 1024 * 1024)
                ranges.Add([]);
            ranges[^1].Add(item);
        }
        var checkpoints = new HubIndex(indexPath, hashes);
        int requests = 0;
        try
        {
            await Parallel.ForEachAsync(ranges, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = connections },
                async (run, token) =>
                {
                    var first = run[0];
                    var last = run[^1].Slice;
                    using var range = new HubClient.RangeReader(client, manifest.Revision.File(first.Slice.File),
                        first.Slice.Offset, last.Offset + last.Length - 1, first.FileBytes, token);
                    foreach (var item in run)
                    {
                        var slice = item.Slice;
                        var digest = await StreamTensorAsync(range, slice.Length, acquired, checkpoints, token);
                        hashes[slice.Name] = digest;
                        await checkpoints.AddedAsync();
                    }
                    Interlocked.Add(ref requests, range.Requests);
                });
        }
        finally
        {
            // All writers have joined. Cancellation must not discard already acquired weights.
            if (pending.Count > 0) await checkpoints.SaveAsync(force: true);
        }
        foreach (var weight in manifest.Weights)
        {
            var slice = weight.Slice;
            _mapped.Add(slice.Name, slice with { File = TensorPath(hashes[slice.Name]), Offset = 0 });
        }
        if (recordProvider) RecordProviderModel(manifest.Revision);
        acquired.Report(0, force: true);
        return new(total, missing, manifest.Weights.Length, requests, total - missing);
    }

    private sealed class HubProgress(long total, Action<long>? report)
    {
        private readonly Lock _gate = new();
        private long _bytes;
        private long _next;

        internal void Report(long bytes, bool force = false)
        {
            if (report == null) return;
            lock (_gate)
            {
                _bytes += bytes;
                long now = Environment.TickCount64;
                if (!force && (_bytes == total || now < _next)) return;
                _next = now + 1000;
                report(_bytes);
            }
        }
    }

    private sealed class HubIndex(string path, ConcurrentDictionary<string, string> entries)
    {
        private int _dirty;
        private int _saving;
        private long _next;

        internal ValueTask AddedAsync()
        {
            Volatile.Write(ref _dirty, 1);
            return SaveAsync();
        }

        // Save the first tensor immediately. Checking while streaming the *next* tensor also protects
        // small completed tensors when the next matrix needs minutes to arrive. Only one writer runs.
        internal async ValueTask SaveAsync(bool force = false)
        {
            if (!force && (Volatile.Read(ref _dirty) == 0 || Environment.TickCount64 < Volatile.Read(ref _next))) return;
            if (Interlocked.CompareExchange(ref _saving, 1, 0) != 0) return;
            try
            {
                Interlocked.Exchange(ref _dirty, 0);
                var draft = path + ".partial";
                File.Delete(draft);
                await using (var file = new FileStream(draft, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    65536, FileOptions.Asynchronous))
                {
                    await file.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(entries), CancellationToken.None);
                    file.Flush(flushToDisk: true);
                }
                File.Move(draft, path, true);
                Volatile.Write(ref _next, Environment.TickCount64 + 2000);
            }
            finally { Volatile.Write(ref _saving, 0); }
        }
    }

    private async Task<string> StreamTensorAsync(HubClient.RangeReader source, long length,
        HubProgress acquired, HubIndex checkpoints, CancellationToken ct)
    {
        string path = Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".incoming");
        byte[] buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(length, 256 * 1024));
        try
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                while (length > 0)
                {
                    int count = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(length, buffer.Length)));
                    sha.AppendData(buffer.AsSpan(0, count));
                    await output.WriteAsync(buffer.AsMemory(0, count), ct);
                    length -= count;
                    acquired.Report(count);
                    await checkpoints.SaveAsync();
                }
            }
            var hash = Convert.ToHexString(sha.GetHashAndReset());
            var target = TensorPath(hash);
            try { File.Move(path, target, false); }
            catch (IOException) when (File.Exists(target))
            {
                if (!await VerifyAsync(target, hash, ct)) File.Move(path, target, true);
            }
            return hash;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            if (File.Exists(path)) File.Delete(path);
        }
    }

    public async Task<string> FetchTokenizerAsync(HubClient client, HubRevision revision, CancellationToken ct)
    {
        var folder = Path.Combine(_directory, ModelKey(revision));
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "tokenizer.json");
        var digestPath = file + ".sha256";
        if (File.Exists(file) && File.Exists(digestPath) && new FileInfo(digestPath).Length == 64 &&
            await VerifyAsync(file, await File.ReadAllTextAsync(digestPath, ct), ct))
            return folder;
        var payload = await client.TokenizerAsync(revision, ct);
        if (payload.Length == 0) throw new InvalidDataException("Empty tokenizer.");
        await File.WriteAllBytesAsync(file + ".partial", payload, ct);
        File.Move(file + ".partial", file, true);
        await File.WriteAllTextAsync(digestPath, Convert.ToHexString(SHA256.HashData(payload)), ct);
        return folder;
    }
}
