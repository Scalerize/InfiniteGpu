using System.Security.Cryptography;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Storage;

/// <summary>Bounded provider-owned directory. Only digest-named tensor files are eligible for eviction.</summary>
public sealed partial class TensorCache : IWeights, IDisposable
{
    private readonly string _directory;
    private readonly long _limit;
    private readonly FileStream _exclusive;
    private readonly Dictionary<string, WeightSlice> _mapped = new(StringComparer.Ordinal);

    public TensorCache(string directory, long limit)
        : this(directory, limit, static path => new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace) { }

    internal TensorCache(string directory, long limit, Func<string, long> freeBytes)
    {
        _freeBytes = freeBytes;
        _limit = limit;
        _directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(_directory);
        _exclusive = new FileStream(Path.Combine(_directory, "cache.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    public WeightSlice Resolve(string name) => _mapped.TryGetValue(name, out var slice)
        ? slice : throw new InvalidDataException("Requested weight was not assigned.");

    public string[] Inventory(int maxEntries) => Files().OrderByDescending(x => x.LastWriteTimeUtc)
        .Take(maxEntries).Select(f => Path.GetFileNameWithoutExtension(f.Name)).ToArray();

    public void TrimToLimit()
    {
        if (!_staging.Wait(0)) throw new InvalidOperationException("The cache is in use.");
        using var pass = new Reservation(_staging);
        if (_mapped.Count != 0) throw new InvalidOperationException("The cache is in use.");
        TrimPipelineFiles(_limit);
    }

    private static async Task<bool> VerifyAsync(string path, string digest, CancellationToken ct)
    {
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexString(await SHA256.HashDataAsync(input, ct)) == digest;
    }

    private string TensorPath(string key)
    {
        if (!WeightDescriptor.ValidKey(key)) throw new InvalidDataException("Invalid tensor cache key.");
        return Path.Combine(_directory, key + ".tensor");
    }

    private IEnumerable<FileInfo> Files() => new DirectoryInfo(_directory).EnumerateFiles("*.tensor")
        .Where(f => (f.Attributes & FileAttributes.ReparsePoint) == 0 &&
            WeightDescriptor.ValidKey(Path.GetFileNameWithoutExtension(f.Name)));

    public void Dispose()
    {
        _exclusive.Dispose();
        _staging.Dispose();
    }
}
