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
        if (definition.Config.Hybrid?.Feedback != null) key += "-codes";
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
    public Task<HubTransfer> FetchAsync(HubClient client, HubManifest manifest, long memoryBytes,
        CancellationToken ct, int connections = DefaultConnections, Action<long>? progress = null, bool cachedOnly = false,
        bool recordProvider = false) =>
        FetchCoreAsync(client, manifest, memoryBytes, ct, connections, progress, cachedOnly, recordProvider, null, 0);

    /// <summary>Verify and copy warm data in one read. Write missing ranges directly into the worker's archive.
    /// A second copy for later runs is optional when storage can only hold the assigned stage.</summary>
    public Task<HubTransfer> StageHubAsync(HubClient client, HubManifest manifest, long memoryBytes, string directory,
        CancellationToken ct, long reserveBytes = 0, int connections = DefaultConnections, Action<long>? progress = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentOutOfRangeException.ThrowIfNegative(reserveBytes);
        return FetchCoreAsync(client, manifest, memoryBytes, ct, connections, progress, false, true, directory, reserveBytes);
    }

    private static long ValidateLayout(HubManifest manifest)
    {
        var shapes = WeightLayout.ForStage(manifest.Stage.Config.Shape, manifest.Stage.Layers,
            manifest.Stage.Workload.ReturnToEmbedding).ToDictionary(x => x.Name, StringComparer.Ordinal);
        long total = 0;
        foreach (var item in manifest.Weights)
        {
            var slice = item.Slice;
            if (!shapes.Remove(slice.Name, out var shape) || slice.Offset < 8 ||
                checked(slice.Offset + slice.Length) > item.FileBytes || !manifest.Revision.IsWeightFile(slice.File))
                throw new InvalidDataException("Invalid remote tensor layout.");
            slice.Validate(shape);
            bool kernelView = slice.File.EndsWith(".bin", StringComparison.Ordinal) &&
                slice.SourceLayout is { Kernel: true, Parts: null };
            if (!kernelView && HubClient.IsConverted(slice.File) != (slice.SourceLayout != null))
                throw new InvalidDataException("Mismatched checkpoint tensor storage.");
            if (slice.SourceLayout != null) TensorSource.Validate(slice, item.FileBytes);
            total = checked(total + slice.Length);
        }
        if (shapes.Count != 0) throw new IOException("Incomplete remote weight manifest.");
        return total;
    }

    private async Task<HubTransfer> FetchCoreAsync(HubClient client, HubManifest manifest, long memoryBytes,
        CancellationToken ct, int connections, Action<long>? progress, bool cachedOnly, bool recordProvider,
        string? directory, long reserveBytes, ArchivePart? part = null)
    {
        if (connections is < 1 or > 8) throw new ArgumentOutOfRangeException(nameof(connections));
        manifest.Revision.Validate();
        manifest.Stage.Validate(memoryBytes);
        long total = part?.Bytes ?? ValidateLayout(manifest);
        if (total > _limit || part?.PrivateBytes > _limit) throw new IOException("Insufficient weight cache.");

        using var pass = await ReserveAsync(ct);
        CleanDrafts(ct);
        if (part is { Replace: true }) ReleasePreviousPhase(directory!);
        var acquired = new HubProgress(total, progress);
        acquired.Report(0, force: true);
        var model = ModelKey(manifest.Revision);
        var indexPath = Path.Combine(_directory, model + ".index");
        var hashes = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var index = new FileInfo(indexPath);
        if (part?.Fragment != true && index.Exists && index.Length is > 0 and <= 16_777_216 && (index.Attributes & FileAttributes.ReparsePoint) == 0)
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
        await using var archive = directory == null ? null : await StageArchive.CreateAsync(directory,
            Array.ConvertAll(manifest.Weights, static item => item.Slice), memoryBytes, ct,
            bytes => PrepareArchive(directory, bytes, reserveBytes,
                manifest.Weights.Select(x => hashes.GetValueOrDefault(x.Slice.Name)).OfType<string>(), ct),
            phase: part?.Replace == true);
        _mapped.Clear();
        var known = manifest.Weights.Where(t => hashes.ContainsKey(t.Slice.Name))
            .Select(t => new CacheTensor(t.Slice.Name, hashes[t.Slice.Name], t.Slice.Length));
        var needed = await RestoreAsync(known, archive, connections, ct, acquired);
        var pending = new List<HubWeight>();
        foreach (var item in manifest.Weights)
        {
            ct.ThrowIfCancellationRequested();
            if (hashes.TryGetValue(item.Slice.Name, out var digest))
            {
                if (needed.Contains(digest)) continue;
                hashes.TryRemove(item.Slice.Name, out _);
            }
            pending.Add(item);
        }

        long missing = pending.Sum(x => x.Slice.Length);
        if (cachedOnly && missing > 0) throw new InvalidDataException("Missing weights in cache-only mode.");
        var copies = ReserveCache(manifest.Stage, needed,
            manifest.Weights.Where(x => hashes.ContainsKey(x.Slice.Name))
                .Select(x => new CacheTensor(x.Slice.Name, hashes[x.Slice.Name], x.Slice.Length)),
            pending.Select(x => new CacheTensor(x.Slice.Name, x.Slice.Name, x.Slice.Length)),
            archive, archive == null ? 0 : part?.PrivateBytes ?? total, missing, reserveBytes, ct, part?.FutureBytes ?? 0);

        if (part?.Fragment == true && (copies.Bytes != 0 || needed.Count != 0 || archive == null))
            throw new InvalidOperationException("Partial rows can only be written to the private stage.");
        var ranges = new List<List<HubWeight>>();
        foreach (var item in pending)
        {
            var previous = ranges.Count == 0 ? null : ranges[^1][^1].Slice;
            if (previous == null || item.Slice.File != previous.File ||
                (item.Slice.SourceLayout?.PreviousEnd ?? item.Slice.Offset) != TensorSource.End(previous) ||
                TensorSource.End(item.Slice) - ranges[^1][0].Slice.Offset > 128L * 1024 * 1024)
                ranges.Add([]);
            ranges[^1].Add(item);
        }
        using var checkpoints = new HubIndex(indexPath, hashes);
        int requests = 0;
        try
        {
            await Parallel.ForEachAsync(ranges, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = connections },
                async (run, token) =>
                {
                    var first = run[0];
                    var last = run[^1].Slice;
                    using var range = new HubClient.RangeReader(client, manifest.Revision.File(first.Slice.File),
                        first.Slice.Offset, TensorSource.End(last) - 1, first.FileBytes, token);
                    foreach (var item in run)
                    {
                        var slice = item.Slice;
                        var digest = await StreamTensorAsync(range, slice, acquired, checkpoints, archive,
                            copies.Includes(slice.Name), token);
                        if (digest == null) continue;
                        hashes[slice.Name] = digest;
                        await checkpoints.AddedAsync();
                    }
                    Interlocked.Add(ref requests, range.Requests);
                });
        }
        finally
        {
            // All writers have joined. Cancellation must not discard already acquired weights.
            if (copies.Bytes > 0) await checkpoints.SaveAsync(force: true);
        }
        ct.ThrowIfCancellationRequested();
        if (archive == null)
        {
            foreach (var weight in manifest.Weights)
            {
                var slice = weight.Slice;
                _mapped.Add(slice.Name, slice with { File = TensorPath(hashes[slice.Name]), Offset = 0, SourceLayout = null });
            }
        }
        else archive.Complete();
        if (recordProvider && (copies.Bytes > 0 || needed.Count > 0)) RecordProviderModel(manifest.Revision);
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

    private sealed class HubIndex(string path, ConcurrentDictionary<string, string> entries) : IDisposable
    {
        // Aliases can arrive through different range readers. In particular, a concurrent
        // rename to the same digest can deny even a read handle on Windows. Serialize the
        // final move and verification, without blocking downloads or unrelated digests.
        private readonly SemaphoreSlim[] _writers = Enumerable.Range(0, 32).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
        private int _dirty;
        private int _saving;
        private long _next;

        internal async ValueTask PublishAsync(string incoming, string target, string digest, CancellationToken ct)
        {
            var gate = _writers[(uint)digest.GetHashCode(StringComparison.Ordinal) % _writers.Length];
            await gate.WaitAsync(ct);
            using var handle = new Reservation(gate);
            if (File.Exists(target) && await VerifyAsync(target, digest, ct)) return;
            File.Move(incoming, target, true);
        }

        public void Dispose()
        {
            foreach (var gate in _writers) gate.Dispose();
        }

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

    private async Task<string?> StreamTensorAsync(HubClient.RangeReader source, WeightSlice slice,
        HubProgress acquired, HubIndex checkpoints, StageArchive? archive, bool retain, CancellationToken ct)
    {
        long length = slice.Length;
        string? path = retain ? Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".incoming") : null;
        byte[] buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(length, 256 * 1024));
        try
        {
            using var sha = retain ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
            bool sequential = true;
            await using (var output = path == null ? null : CreateOutput(path, TensorTransfer.NeedsScratch(slice)))
            {
                if (slice.SourceLayout != null)
                {
                    sequential = await WriteConvertedAsync(source, slice, output, archive, acquired, sha, ct);
                    length = 0;
                }
                while (length > 0)
                {
                    int count = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(length, buffer.Length)));
                    if (count <= 0) throw new EndOfStreamException("Incomplete tensor range.");
                    var data = buffer.AsMemory(0, count);
                    if (archive != null) await archive.WriteAsync(slice.Name, slice.Length - length, data, ct);
                    if (output != null)
                    {
                        sha!.AppendData(data.Span);
                        await output.WriteAsync(data, ct);
                    }
                    // A long uncached range can follow a completed cached matrix too.
                    await checkpoints.SaveAsync();
                    length -= count;
                    acquired.Report(count);
                }
            }
            if (path == null) return null;
            var hash = sequential ? Convert.ToHexString(sha!.GetHashAndReset()) : await ConvertedHashAsync(path, ct);
            await checkpoints.PublishAsync(path, TensorPath(hash), hash, ct);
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
        revision.Validate();
        // A pinned revision can provide two different vocabularies of the same size.
        // The on-disk source identity must match the one selected at inspection.
        string source = revision.CompatibleTokenizer ? LocalVocabulary.Compatibility + "tokenizer.json" : "tokenizer.json";
        var folder = Path.Combine(_directory, ModelKey(revision.Repository + "\0" + source, revision.Commit));
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "tokenizer.json");
        var digestPath = file + ".sha256";
        if (new FileInfo(file) is { Exists: true, Length: > 0 } cached &&
            cached.Length <= revision.ReadPolicy.MaxMetadataBytes &&
            (revision.VocabularyBytes == 0 || revision.VocabularyBytes == cached.Length) &&
            File.Exists(digestPath) && new FileInfo(digestPath).Length == 64 &&
            await VerifyAsync(file, revision.VocabularyDigest?.ToUpperInvariant() ??
                await File.ReadAllTextAsync(digestPath, ct), ct))
            return folder;
        var payload = await client.TokenizerAsync(revision, ct);
        if (payload.Length == 0) throw new InvalidDataException("Empty tokenizer.");
        string temporary = file + ".partial";
        try
        {
            await File.WriteAllBytesAsync(temporary, payload, ct);
            File.Move(temporary, file, true);
            await File.WriteAllTextAsync(digestPath, revision.VocabularyDigest?.ToUpperInvariant() ??
                Convert.ToHexString(SHA256.HashData(payload)), ct);
        }
        finally { File.Delete(temporary); }
        return folder;
    }
}
