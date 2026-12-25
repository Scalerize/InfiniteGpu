using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Storage;

public sealed partial class TensorCache
{
    // One instance owns the provider directory. Also serialize stages on the same
    // instance so no downloader can remove a second one's pending file or index.
    private readonly SemaphoreSlim _staging = new(1, 1);
    private readonly Func<string, long> _freeBytes;

    private readonly struct Reservation(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    private async ValueTask<Reservation> ReserveAsync(CancellationToken ct)
    {
        await _staging.WaitAsync(ct);
        return new(_staging);
    }

    private IEnumerable<FileInfo> StagedFiles() => Files().Concat(PipelineIndexes());

    private void CleanDrafts(CancellationToken ct)
    {
        foreach (var draft in new DirectoryInfo(_directory).EnumerateFiles("*.incoming"))
        {
            ct.ThrowIfCancellationRequested();
            if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(draft.Name), "N", out _) &&
                (draft.Attributes & FileAttributes.ReparsePoint) == 0) TryEvict(draft);
        }
    }

    private static bool TryEvict(FileInfo file)
    {
        try
        {
            // A reader outside this cache instance may still be using a file.
            using var handle = new FileStream(file.FullName, FileMode.Open, FileAccess.Read,
                FileShare.None, 1, FileOptions.DeleteOnClose);
            return true;
        }
        catch (Exception e) when (IsCacheMiss(e)) { return false; }
    }

    private bool SharesVolume(string path) => string.Equals(Path.GetPathRoot(_directory),
        Path.GetPathRoot(Path.GetFullPath(path)), OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static bool Required(FileInfo file, HashSet<string> keys) =>
        file.Extension.Equals(".tensor", StringComparison.OrdinalIgnoreCase) &&
        keys.Contains(Path.GetFileNameWithoutExtension(file.Name));

    // Before preallocating the private file, take the exact header and all scratch
    // space into account. Preserve the current stage's cache hits until verified if
    // possible. Never delete cache files on a different volume to make space here.
    private void PrepareArchive(string directory, long allocation, long reserve, IEnumerable<string> assigned,
        CancellationToken ct)
    {
        long required = checked(allocation + reserve);
        long free = _freeBytes(directory);
        if (free >= required) return;
        if (!SharesVolume(directory)) throw NoSpace();
        var keys = assigned.ToHashSet(StringComparer.Ordinal);
        var files = StagedFiles().OrderBy(f => Required(f, keys)).ThenBy(f => f.LastWriteTimeUtc).ToArray();
        if (required - free > files.Sum(f => f.Length)) throw NoSpace();
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            if (TryEvict(file) && _freeBytes(directory) >= required) return;
        }
        throw NoSpace();
    }

    private TensorCopies ReserveCache(StageDefinition stage, HashSet<string> needed, IEnumerable<CacheTensor> warm,
        IEnumerable<CacheTensor> pending, StageArchive? archive, long privateBytes, long missing, long reserveBytes,
        CancellationToken ct, long futureBytes = 0)
    {
        if (archive != null)
        {
            if (_freeBytes(archive.Stream.Name) < reserveBytes) throw NoSpace();
            if (!SharesVolume(archive.Stream.Name)) reserveBytes = 0;
        }
        // The configured budget, like PipelinePlanner.DiskBytes, counts payload,
        // scratch and any duplicate cache copies. At this point verified hits are
        // safe in the private file, even if a reduced quota cannot keep them all.
        long budget = _limit - privateBytes;
        var files = StagedFiles().OrderBy(f => f.LastWriteTimeUtc).ToArray();
        long pinned = files.Where(f => Required(f, needed)).Sum(f => f.Length);
        if (pinned > budget)
        {
            if (archive == null) throw NoSpace();
            var keep = TensorCopies.Select(stage, warm, pinned, budget, ct, verifiedOnly: true);
            needed.RemoveWhere(key => !keep.Includes(key));
            pinned = keep.Bytes;
        }

        var copies = TensorCopies.Select(stage, pending, missing, budget - pinned - futureBytes, ct);
        long used = files.Sum(f => f.Length);
        long free = _freeBytes(_directory) - reserveBytes;
        foreach (var file in files)
        {
            if (used <= budget - copies.Bytes && free >= copies.Bytes) break;
            ct.ThrowIfCancellationRequested();
            if (Required(file, needed) || !TryEvict(file)) continue;
            used -= file.Length;
            if (free < copies.Bytes) free = _freeBytes(_directory) - reserveBytes;
        }
        long remaining = Math.Min(budget - used, _freeBytes(_directory) - reserveBytes);
        if (remaining < 0 || archive == null && remaining < missing) throw NoSpace();
        // Another process may have reserved volume space during the eviction.
        // Shrink only the optional copy, never the active archive or its scratch.
        return remaining < copies.Bytes ? TensorCopies.Select(stage, pending, missing, remaining, ct) : copies;
    }

    private static IOException NoSpace() => new("Insufficient free disk capacity on provider.");
}
