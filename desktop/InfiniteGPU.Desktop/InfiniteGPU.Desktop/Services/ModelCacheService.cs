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
    private sealed record Account(string Provider, string Id);
    private volatile Account? _account;

    // The provider is obtained from the authenticated session endpoint. Neither
    // this identifier nor the API location is persisted in clear text.
    internal void UseAccount(Uri? api = null, string? provider = null)
    {
        var binding = api is { IsAbsoluteUri: true } && !string.IsNullOrWhiteSpace(provider)
            ? new Account(provider, Convert.ToHexString(SHA256.HashData(
                JsonSerializer.SerializeToUtf8Bytes(new { Api = api.AbsoluteUri, Provider = provider }))))
            : null;
        lock (_gate)
        {
            _account = binding;
            Interlocked.Increment(ref _revision);
        }
    }

    private sealed record Entry(string Reference, string Digest, long Length, long Accessed, string? SourceDigest = null,
        string? WeightScope = null, string? Owner = null)
    {
        internal string Key => IndexKey(Owner!, Reference);
        internal bool Matches(string? expected, long size, string? scope) => size > 0
            ? Length == size && WeightScope == scope && string.Equals(expected, SourceDigest, StringComparison.OrdinalIgnoreCase)
            : SourceDigest == null && (expected == null || Digest.Equals(expected, StringComparison.OrdinalIgnoreCase));
    }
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
    private static string IndexKey(string owner, string reference) => owner + ":" + reference;
    private string Metadata(string key) => Path.Combine(_directory,
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".meta");

    internal static bool Safe(string? key) => Safe(key, out _);
    private static bool Safe(string? key, out ArtifactAddress item) => ArtifactReference.TryParse(key, out item) &&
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
                        if (entry == null || !Digest(entry.Owner) || !Safe(entry.Reference) || !Digest(entry.Digest) ||
                            entry.SourceDigest != null && !Digest(entry.SourceDigest) ||
                            entry.WeightScope != null && (entry.SourceDigest == null || !Digest(entry.WeightScope)) ||
                            Metadata(entry.Key) != file.FullName || !Available(entry))
                        {
                            TryDelete(file.FullName);
                            continue;
                        }
                        _index[entry.Key] = entry with { Accessed = ++_access };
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
        lock (_gate)
        {
            if (_account is not { } account) return Array.Empty<string>();
            return _index.Values.Where(e => e.Owner == account.Id)
                .OrderByDescending(e => e.Accessed).Take(64).Select(e => e.Reference).ToArray();
        }
    }

    internal async Task<VerifiedModel> GetOrFetchAsync(string reference, string? expected,
        Func<string, CancellationToken, Task<byte[]>> download, CancellationToken ct,
        Func<byte[], CancellationToken, Task<byte[]>>? expand = null, long size = 0, OnnxPackageDto? package = null,
        string? provider = null)
    {
        ct.ThrowIfCancellationRequested();
        if (expand != null && (expected == null || size <= 0 || size > _maxFile))
            throw new InvalidDataException("A verified, bounded ONNX stage is required.");
        if (expected != null && !Digest(expected)) throw new InvalidDataException("Invalid ONNX digest.");
        var account = _account;
        var safe = account != null && Safe(reference, out var item) && _capacity > 0 &&
            (provider == null || account.Provider == provider) &&
            (item.FileType != TaskUploadFileType.PlanStage || provider != null && expected != null);
        var scope = safe && expand != null ? WeightScope(reference, package, provider, account!.Id) : null;
        if (package != null && scope == null) safe = false;
        if (safe) Initialize();
        string key = safe ? IndexKey(account!.Id, reference) : reference;
        var stripe = _stripes[StringComparer.Ordinal.GetHashCode(key) & (_stripes.Length - 1)];
        await stripe.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            CheckSession();
            if (safe && _ready && await ReadAsync(Snapshot(key, expected, expand != null ? size : 0, scope), ct)
                    .ConfigureAwait(false) is { } hit)
            {
                CheckSession();
                return hit;
            }
            CheckSession();
            var bytes = await download(reference, ct).ConfigureAwait(false);
            CheckSession();
            if (bytes.LongLength == 0 || bytes.LongLength > _maxFile) throw new InvalidDataException("Invalid ONNX length.");
            var hash = SHA256.HashData(bytes);
            var digest = Convert.ToHexString(hash);
            if (expected != null && !expected.Equals(digest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("ONNX digest mismatch. Execution refused.");
            // Verify the compiler's compact stage before a range request. The sandbox and
            // cache use the digest of the reconstructed self-contained model afterwards.
            if (expand != null)
            {
                // A new plan gets a new reference. Authorize and verify its
                // descriptor first. A matching frozen stage may then reuse the
                // checked, materialized model of another round of this task.
                var previous = package?.Captured != true || scope == null || !_ready ? null :
                    await ReadAsync(Equivalent(account!.Id, scope, digest, size), ct)
                    .ConfigureAwait(false);
                if (previous != null) (bytes, hash) = (previous.Bytes, previous.Hash);
                else
                {
                    CheckSession();
                    bytes = await expand(bytes, ct).ConfigureAwait(false);
                    if (bytes.LongLength != size) throw new InvalidDataException("Unexpected ONNX model size.");
                    hash = SHA256.HashData(bytes);
                }
                digest = Convert.ToHexString(hash);
            }
            CheckSession();
            if (safe && _ready && bytes.LongLength <= _capacity)
            {
                await _publish.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    CheckSession();
                    await StoreAsync(account!, reference, bytes, digest, expand == null ? null : expected, scope, ct)
                        .ConfigureAwait(false);
                }
                catch (Exception e) when (FileError(e)) { /* Caching is optional, the verified bytes are still usable. */ }
                finally { _publish.Release(); }
            }
            CheckSession();
            return new(bytes, hash);
        }
        finally { stripe.Release(); }

        void CheckSession()
        {
            ct.ThrowIfCancellationRequested();
            if (!ReferenceEquals(account, _account))
                throw new OperationCanceledException("The provider session changed while loading a model.", ct);
        }
    }

    private static string? WeightScope(string reference, OnnxPackageDto? package, string? provider, string owner)
    {
        if (string.IsNullOrWhiteSpace(provider) || package?.Revision is not { Length: 40 } revision ||
            !revision.All(char.IsAsciiHexDigit) || (package.Captured || package.Digest != null) && !Digest(package.Digest) ||
            !ArtifactReference.TryParse(reference, out var item) || item.FileType != TaskUploadFileType.PlanStage)
            return null;
        // The entire package includes graph identity, base revision, named
        // adapter origins and any additional bindings. Persist only its digest.
        var binding = JsonSerializer.SerializeToUtf8Bytes(new
        {
            item.TaskId, Owner = owner, Package = package,
            Materializer = typeof(ModelCacheService).Module.ModuleVersionId
        });
        return Convert.ToHexString(SHA256.HashData(binding));
    }

    private Entry? Snapshot(string key, string? expected, long size, string? scope)
    {
        lock (_gate)
        {
            if (!_index.TryGetValue(key, out var entry)) return null;
            if (entry.Matches(expected, size, scope)) return entry;
            Remove(entry, null);
            return null;
        }
    }

    private Entry? Equivalent(string owner, string scope, string source, long size)
    {
        lock (_gate) return _index.Values.FirstOrDefault(entry => entry.Owner == owner && entry.Matches(source, size, scope));
    }

    private async Task<VerifiedModel?> ReadAsync(Entry? entry, CancellationToken ct)
    {
        if (entry == null) return null;
        var key = entry.Key;
        try
        {
            if (Available(entry))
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
                        // Another reference may inspect this entry while the
                        // original reference is evicted or rebound to a new pin.
                        if (ReferenceEquals(_index.GetValueOrDefault(key), entry))
                        {
                            _index[key] = entry with { Accessed = ++_access };
                            try { File.SetLastWriteTimeUtc(Metadata(key), DateTime.UtcNow); }
                            catch (Exception e) when (FileError(e)) { }
                        }
                    }
                    return new(bytes, hash);
                }
            }
        }
        catch (Exception e) when (FileError(e)) { }
        lock (_gate)
            if (ReferenceEquals(_index.GetValueOrDefault(key), entry)) Remove(entry, null);
        return null;
    }

    private void Remove(Entry entry, string? protect)
    {
        if (!_index.Remove(entry.Key)) return;
        TryDelete(Metadata(entry.Key));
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

    private async Task StoreAsync(Account account, string reference, byte[] data, string digest, string? sourceDigest, string? scope,
        CancellationToken ct)
    {
        bool CanPublish() => ReferenceEquals(account, _account) && data.LongLength <= _capacity && _limit > 0;
        Entry entry;
        long reservation;
        lock (_gate)
        {
            if (!CanPublish()) return;
            reservation = _capacity;
            Evict(data.LongLength, digest);
            entry = new(reference, digest, data.LongLength, ++_access, sourceDigest, scope, account.Id);
        }
        var target = ObjectPath(digest);
        if (!Available(entry) || !await MatchesAsync(target, digest, ct).ConfigureAwait(false))
            await AtomicAsync(target, data, ct).ConfigureAwait(false);
        await AtomicAsync(Metadata(entry.Key), JsonSerializer.SerializeToUtf8Bytes(entry), ct).ConfigureAwait(false);
        lock (_gate)
        {
            // A logout or budget change can race a lengthy disk write. Keep
            // the content only if some other authorized entry still uses it.
            if (!CanPublish())
            {
                TryDelete(Metadata(entry.Key));
                if (!_index.Values.Any(x => x.Digest == digest)) TryDelete(target);
                return;
            }
            if (_capacity < reservation) Evict(data.LongLength, digest);
            _index[entry.Key] = entry;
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
