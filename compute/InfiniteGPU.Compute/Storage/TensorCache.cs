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
    {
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
        if (_mapped.Count != 0) throw new InvalidOperationException("The cache is in use.");
        var files = Files().OrderBy(f => f.LastWriteTimeUtc).ToArray();
        long bytes = files.Sum(f => f.Length);
        foreach (var file in files)
        {
            if (bytes <= _limit) break;
            bytes -= file.Length;
            file.Delete();
        }
    }

    public async Task<WeightDescriptor[]> PrepareAsync(WeightManifest manifest, long memoryBytes, CancellationToken ct)
    {
        manifest.Validate(memoryBytes, _limit);
        var pending = new List<WeightDescriptor>();
        var needed = new HashSet<string>(StringComparer.Ordinal);
        _mapped.Clear();
        foreach (var weight in manifest.Weights)
        {
            var path = TensorPath(weight.Sha256);
            _mapped.Add(weight.Name, weight.Slice(path));
            if (!needed.Add(weight.Sha256)) continue;
            var file = new FileInfo(path);
            if (file.Exists)
            {
                if ((file.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Unexpected cache link.");
                if (file.Length == weight.Bytes && await VerifyAsync(path, weight.Sha256, ct))
                {
                    file.LastWriteTimeUtc = DateTime.UtcNow;
                    continue;
                }
                file.Delete();
            }
            pending.Add(weight);
        }

        var unused = Files().Where(f => !needed.Contains(Path.GetFileNameWithoutExtension(f.Name)))
            .OrderBy(f => f.LastWriteTimeUtc).ToArray();
        long used = checked(unused.Sum(f => f.Length) + manifest.DistinctBytes);
        foreach (var file in unused)
        {
            if (used <= _limit) break;
            used -= file.Length;
            file.Delete();
        }
        var disk = new DriveInfo(Path.GetPathRoot(_directory)!);
        if (disk.AvailableFreeSpace < pending.Sum(x => x.Bytes))
            throw new IOException("Insufficient free disk capacity on provider.");
        return pending.ToArray();
    }

    public async Task StoreAsync(WeightDescriptor weight, Func<int, CancellationToken, ValueTask<byte[]>> read,
        CancellationToken ct)
    {
        var path = TensorPath(weight.Sha256);
        var incoming = path + "." + Guid.NewGuid().ToString("N") + ".incoming";
        try
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var stream = new FileStream(incoming, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                long left = weight.Bytes;
                while (left > 0)
                {
                    var bytes = await read((int)Math.Min(left, int.MaxValue), ct);
                    if (bytes.Length == 0 || bytes.Length > left) throw new InvalidDataException("Invalid tensor block length.");
                    sha.AppendData(bytes);
                    await stream.WriteAsync(bytes, ct);
                    left -= bytes.Length;
                }
            }
            if (!string.Equals(Convert.ToHexString(sha.GetHashAndReset()), weight.Sha256, StringComparison.Ordinal))
                throw new InvalidDataException("Tensor digest mismatch.");
            File.Move(incoming, path, false);
        }
        finally { if (File.Exists(incoming)) File.Delete(incoming); }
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

    public void Dispose() => _exclusive.Dispose();
}
