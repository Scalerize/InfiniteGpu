using System.Buffers;
using System.Security.Cryptography;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Storage;

public sealed partial class TensorCache
{
    private const int DefaultConnections = 3;

    // One read and digest per distinct cache object, even for shared projections.
    // The archive is private until Complete. Failed entries are filled again from
    // their original range. Cancellation discards the whole uncommitted file.
    private async Task<HashSet<string>> RestoreAsync(IEnumerable<CacheTensor> entries, StageArchive? archive,
        int concurrency, CancellationToken ct, HubProgress? progress = null)
    {
        var groups = entries.GroupBy(t => t.Key, StringComparer.Ordinal).ToArray();
        if (groups.Length == 0) return new(StringComparer.Ordinal);

        var valid = new bool[groups.Length];
        var parallel = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = concurrency };
        await Parallel.ForAsync(0, groups.Length, parallel, async (i, token) =>
        {
            var group = groups[i];
            var file = new FileInfo(TensorPath(group.Key));
            if (!file.Exists) return;
            if ((file.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Unexpected cache link.");

            long bytes = file.Length;
            bool views = group.First().View != null;
            if (group.Any(t => t.Bytes != bytes))
            {
                // A stale full-model index must not evict an unrelated tensor.
                if (!views) file.Delete();
                return;
            }
            if (archive == null) valid[i] = await VerifyAsync(file.FullName, group.Key, token);
            else if (views) valid[i] = await RestoreViewsAsync(group, archive, file, token);
            else
            {
                long[] offsets = group.Select(t => archive.Offset(t.Name)).ToArray();
                var actual = await CopyWithHashAsync(file.FullName, archive.Stream, token, bytes, offsets);
                valid[i] = Convert.ToHexString(actual) == group.Key;
            }

            if (valid[i])
            {
                file.LastWriteTimeUtc = DateTime.UtcNow;
                progress?.Report(group.Sum(t => t.View?.Length ?? t.Bytes));
            }
            else file.Delete();
        });
        return groups.Where((_, i) => valid[i]).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
    }

    private static async Task<byte[]> CopyWithHashAsync(string source, FileStream output, CancellationToken ct,
        long? expectedBytes = null, long[]? offsets = null, WeightSlice? view = null)
    {
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read,
            1, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (expectedBytes != null && input.Length != expectedBytes)
            throw new InvalidDataException("Cached tensor length changed during staging.");

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(input.Length, 256 * 1024));
        try
        {
            long position = 0, written = 0;
            while (await input.ReadAsync(buffer, ct) is int n && n > 0)
            {
                sha.AppendData(buffer.AsSpan(0, n));
                int count = view == null ? n : Compact(view, buffer.AsSpan(0, n), position);
                position += n;
                if (count == 0) continue;
                var block = buffer.AsMemory(0, count);
                if (offsets == null) await output.WriteAsync(block, ct);
                else
                    foreach (long start in offsets)
                        await RandomAccess.WriteAsync(output.SafeFileHandle, block, checked(start + written), ct);
                written += count;
            }
            if (view != null && written != view.Length) return [];
            return sha.GetHashAndReset();
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}
