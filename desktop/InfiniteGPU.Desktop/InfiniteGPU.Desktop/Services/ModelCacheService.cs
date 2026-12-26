using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Desktop.Services;

internal sealed record VerifiedModel(byte[] Bytes, byte[] Hash);

/// <summary>Immutable ONNX objects addressed by content. Only stable, authorized artifact references enter the index.</summary>
public sealed class ModelCacheService
{
    private sealed record Entry(string Reference, string Digest, long Length, long Accessed, string? SourceDigest = null);
    private readonly Dictionary<string, Entry> _index = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private readonly SemaphoreSlim _publish = new(1, 1);
    private readonly SemaphoreSlim[] _stripes = Enumerable.Range(0, 16).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly string _directory;
    private readonly int _limit;
    private long _capacity;
    private readonly long _maxFile;
    private bool _ready;
    private long _access;
    private long _revision;
    internal long Revision => Interlocked.Read(ref _revision);

    internal void UseBudget(int mebibytes)
    {
        lock (_gate)
        {
            _capacity = checked(mebibytes * 1048576L);
            Evict(0, null);
        }
    }

    public ModelCacheService(ExecutionSettings settings)
#if INFINITEGPU_LOCAL_PREVIEW
        : this(settings, Path.Combine(Constants.Constants.PreviewRoot, "OnnxCache", "v2")) { }
#else
        : this(settings, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "InfiniteGPU", "OnnxCache", "v2")) { }
#endif

    internal ModelCacheService(ExecutionSettings settings, string directory)
    {
        _directory = Path.GetFullPath(directory);
        _limit = settings.MaxCachedModels;
        _capacity = settings.MaxCacheMiB * 1048576L;
        _maxFile = settings.MaxArtifactMiB * 1048576L;
    }

    private string ObjectPath(string digest) => Path.Combine(_directory, digest + ".onnx");
    private string Metadata(string key) => Path.Combine(_directory,
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".meta");

    internal static bool Safe(string? key) => ArtifactReference.TryParse(key, out var item) &&
        item.FileType is TaskUploadFileType.Model or TaskUploadFileType.PlanStage &&
        item.FileExtension.Equals("onnx", StringComparison.OrdinalIgnoreCase) && item.ToString() == key;
    private static bool Digest(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
    private static bool FileError(Exception e) => e is IOException or UnauthorizedAccessException;
    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception e) when (FileError(e)) { }
    }

    public void Initialize()
    {
        lock (_gate)
        {
            if (_ready || _capacity == 0) return;
            try
            {
                var root = Directory.CreateDirectory(_directory);
                if (root.Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
                foreach (var file in root.EnumerateFiles("*.meta").OrderBy(f => f.LastWriteTimeUtc))
                {
                    if (!Digest(Path.GetFileNameWithoutExtension(file.Name)) ||
                        file.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                    try
                    {
                        var entry = file.Length is > 0 and <= 8192
                            ? JsonSerializer.Deserialize<Entry>(File.ReadAllBytes(file.FullName)) : null;
                        if (entry == null || !Safe(entry.Reference) || !Digest(entry.Digest) ||
                            entry.SourceDigest != null && !Digest(entry.SourceDigest) ||
                            Metadata(entry.Reference) != file.FullName || !Available(entry))
                        {
                            TryDelete(file.FullName);
                            continue;
                        }
                        _index[entry.Reference] = entry with { Accessed = ++_access };
                    }
                    catch (JsonException) { TryDelete(file.FullName); }
                    catch (Exception e) when (FileError(e)) { }
                }
                Evict(0, null);
                var used = _index.Values.Select(e => e.Digest).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var file in root.EnumerateFiles("*.onnx"))
                {
                    var digest = Path.GetFileNameWithoutExtension(file.Name);
                    if (Digest(digest) && !used.Contains(digest) && !file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        TryDelete(file.FullName);
                }
                foreach (var partial in root.EnumerateFiles("*.part"))
                    if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(partial.Name), "N", out _) &&
                        partial.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-1)) TryDelete(partial.FullName);
                _ready = true;
            }
            catch (Exception e) when (FileError(e)) { _index.Clear(); }
        }
    }

    private bool Available(Entry entry)
    {
        var file = new FileInfo(ObjectPath(entry.Digest));
        return entry.Length is > 0 && entry.Length <= _maxFile && file.Exists && file.Length == entry.Length &&
            !file.Attributes.HasFlag(FileAttributes.ReparsePoint);
    }

    public IReadOnlyList<string> GetCachedModelUrls()
    {
        lock (_gate) return _index.Values.OrderByDescending(e => e.Accessed).Take(64).Select(e => e.Reference).ToArray();
    }

    internal async Task<VerifiedModel> GetOrFetchAsync(string reference, string? expected,
        Func<string, CancellationToken, Task<byte[]>> download, CancellationToken ct,
        Func<byte[], CancellationToken, Task<byte[]>>? expand = null, long size = 0)
    {
        ct.ThrowIfCancellationRequested();
        if (expand != null && (expected == null || size <= 0 || size > _maxFile))
            throw new InvalidDataException("A verified, bounded ONNX stage is required.");
        if (expected != null && !Digest(expected)) throw new InvalidDataException("Invalid ONNX digest.");
        var safe = Safe(reference) && _capacity > 0;
        if (safe) Initialize();
        var stripe = _stripes[StringComparer.Ordinal.GetHashCode(reference) & (_stripes.Length - 1)];
        await stripe.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (safe && _ready && await ReadAsync(reference, expected, expand != null ? size : 0, ct)
                    .ConfigureAwait(false) is { } hit) return hit;
            var bytes = await download(reference, ct).ConfigureAwait(false);
            if (bytes.LongLength == 0 || bytes.LongLength > _maxFile) throw new InvalidDataException("Invalid ONNX length.");
            var hash = SHA256.HashData(bytes);
            var digest = Convert.ToHexString(hash);
            if (expected != null && !expected.Equals(digest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("ONNX digest mismatch. Execution refused.");
            // Verify the compiler's compact stage before a range request. The sandbox and
            // cache use the digest of the reconstructed self-contained model afterwards.
            if (expand != null)
            {
                bytes = await expand(bytes, ct).ConfigureAwait(false);
                if (bytes.LongLength != size) throw new InvalidDataException("Unexpected ONNX model size.");
                hash = SHA256.HashData(bytes);
                digest = Convert.ToHexString(hash);
            }
            if (safe && _ready && bytes.LongLength <= _capacity)
            {
                await _publish.WaitAsync(ct).ConfigureAwait(false);
                try { await StoreAsync(reference, bytes, digest, expand == null ? null : expected, ct).ConfigureAwait(false); }
                catch (Exception e) when (FileError(e)) { /* Caching is optional, the verified bytes are still usable. */ }
                finally { _publish.Release(); }
            }
            return new(bytes, hash);
        }
        finally { stripe.Release(); }
    }

    private async Task<VerifiedModel?> ReadAsync(string reference, string? expected, long size, CancellationToken ct)
    {
        Entry? entry;
        lock (_gate) entry = _index.GetValueOrDefault(reference);
        if (entry == null) return null;
        try
        {
            bool matches = size > 0
                ? entry.Length == size && string.Equals(expected, entry.SourceDigest, StringComparison.OrdinalIgnoreCase)
                : entry.SourceDigest == null && (expected == null || entry.Digest.Equals(expected, StringComparison.OrdinalIgnoreCase));
            if (matches && Available(entry))
            {
                await using var stream = new FileStream(ObjectPath(entry.Digest), FileMode.Open, FileAccess.Read,
                    FileShare.Read | FileShare.Delete, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
                var bytes = GC.AllocateUninitializedArray<byte>(checked((int)entry.Length));
                await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
                var hash = SHA256.HashData(bytes);
                if (entry.Digest == Convert.ToHexString(hash))
                {
                    lock (_gate)
                    {
                        if (_index.ContainsKey(reference))
                        {
                            _index[reference] = entry with { Accessed = ++_access };
                            try { File.SetLastWriteTimeUtc(Metadata(reference), DateTime.UtcNow); }
                            catch (Exception e) when (FileError(e)) { }
                        }
                    }
                    return new(bytes, hash);
                }
            }
        }
        catch (Exception e) when (FileError(e)) { }
        lock (_gate) Remove(entry, null);
        return null;
    }

    private void Remove(Entry entry, string? protect)
    {
        if (!_index.Remove(entry.Reference)) return;
        TryDelete(Metadata(entry.Reference));
        if (protect != entry.Digest && !_index.Values.Any(x => x.Digest == entry.Digest))
            TryDelete(ObjectPath(entry.Digest));
        Interlocked.Increment(ref _revision);
    }

    private void Evict(long incoming, string? digest)
    {
        long used = _index.Values.Where(e => e.Digest != digest).DistinctBy(e => e.Digest).Sum(e => e.Length);
        foreach (var entry in _index.Values.OrderBy(e => e.Accessed).ToArray())
        {
            if (used + incoming <= _capacity && _index.Count + (digest == null ? 0 : 1) <= _limit) break;
            Remove(entry, digest);
            if (entry.Digest != digest && !_index.Values.Any(x => x.Digest == entry.Digest)) used -= entry.Length;
        }
    }

    private async Task StoreAsync(string key, byte[] data, string digest, string? sourceDigest, CancellationToken ct)
    {
        Entry entry;
        lock (_gate)
        {
            Evict(data.LongLength, digest);
            entry = new(key, digest, data.LongLength, ++_access, sourceDigest);
        }
        var target = ObjectPath(digest);
        if (!Available(entry) || !await MatchesAsync(target, digest, ct).ConfigureAwait(false))
            await AtomicAsync(target, data, ct).ConfigureAwait(false);
        await AtomicAsync(Metadata(key), JsonSerializer.SerializeToUtf8Bytes(entry), ct).ConfigureAwait(false);
        lock (_gate)
        {
            _index[key] = entry;
            Interlocked.Increment(ref _revision);
        }
    }

    private static async Task<bool> MatchesAsync(string file, string expected, CancellationToken ct)
    {
        await using var stream = File.OpenRead(file);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false)) == expected;
    }

    private async Task AtomicAsync(string target, byte[] payload, CancellationToken ct)
    {
        var partial = Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".part");
        try
        {
            await using (var stream = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                65536, FileOptions.Asynchronous))
                await stream.WriteAsync(payload, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            File.Move(partial, target, true);
        }
        finally { TryDelete(partial); }
    }
}
