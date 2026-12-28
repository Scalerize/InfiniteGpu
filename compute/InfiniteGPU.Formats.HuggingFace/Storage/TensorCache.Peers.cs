using System.Security.Cryptography;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Storage;

public sealed partial class TensorCache
{
    /// <summary>Verify while writing directly into the private file. The peer sends identical
    /// tensor contents only once, even when several layer names refer to the same digest.</summary>
    internal async Task StagePeerAsync(WeightManifest manifest, string directory, long memory,
        Func<string[], CancellationToken, Task> request, Func<int, CancellationToken, ValueTask<byte[]>> read,
        CancellationToken ct)
    {
        manifest.Validate(memory, _limit);
        var stage = manifest.Definition;
        var job = stage.Workload;
        var history = PipelinePlanner.AttentionFileBytes(stage.Config.Shape, job, stage.Layers);
        long reserve = checked(history + (stage.First ? job.LeaderTokenizerFileBytes + job.LeaderScratchBytes +
            job.LeaderMediaFileBytes + job.LeaderCodeFileBytes(stage.Config.Shape) : 0));
        var slices = Array.ConvertAll(manifest.Weights, w => w.Slice(TensorPath(w.Sha256)));
        long total = slices.Sum(w => w.Length);
        if (total > _limit - reserve) throw new IOException("Stage exceeds the provider storage limit.");
        using var pass = await ReserveAsync(ct);
        CleanDrafts(ct);
        _mapped.Clear();
        await using var archive = await StageArchive.CreateAsync(directory, slices, memory, ct,
            bytes => PrepareArchive(directory, bytes, reserve, manifest.Weights.Select(w => w.Sha256), ct));

        var known = manifest.Weights.Select(w => new CacheTensor(w.Name, w.Sha256, w.Bytes));
        var needed = await RestoreAsync(known, archive, DefaultConnections, ct);
        var pending = manifest.Weights.Where(w => !needed.Contains(w.Sha256))
            .GroupBy(w => w.Sha256, StringComparer.Ordinal).ToArray();

        long missing = pending.Sum(group => group.First().Bytes);
        var copies = ReserveCache(stage, needed,
            manifest.Weights.Where(w => needed.Contains(w.Sha256)).Select(w => new CacheTensor(w.Name, w.Sha256, w.Bytes)),
            pending.SelectMany(g => g).Select(w => new CacheTensor(w.Name, w.Sha256, w.Bytes)),
            archive, checked(total + reserve), missing, reserve, ct);
        await request(pending.Select(group => group.Key).ToArray(), ct);
        foreach (var group in pending)
            await ReceiveTensorAsync(archive, group, read, copies.Includes(group.Key), ct);
        ct.ThrowIfCancellationRequested();
        archive.Complete();
    }

    private async Task ReceiveTensorAsync(StageArchive archive, IGrouping<string, WeightDescriptor> group,
        Func<int, CancellationToken, ValueTask<byte[]>> read, bool retain, CancellationToken ct)
    {
        string path = TensorPath(group.Key);
        string? incoming = retain ? Path.Combine(_directory, $"{Guid.NewGuid():N}.incoming") : null;
        try
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var stream = incoming == null ? null : new FileStream(incoming, FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                long length = group.First().Bytes;
                var names = group.Select(w => w.Name).ToArray();
                for (long offset = 0; offset < length;)
                {
                    var bytes = await read((int)Math.Min(length - offset, int.MaxValue), ct);
                    if (bytes.Length == 0 || bytes.Length > length - offset)
                        throw new InvalidDataException("Invalid tensor block length.");
                    sha.AppendData(bytes);
                    foreach (string name in names) await archive.WriteAsync(name, offset, bytes, ct);
                    if (stream != null) await stream.WriteAsync(bytes, ct);
                    offset += bytes.Length;
                }
            }
            if (!string.Equals(Convert.ToHexString(sha.GetHashAndReset()), group.Key, StringComparison.Ordinal))
                throw new InvalidDataException("Tensor digest mismatch.");
            if (incoming != null) File.Move(incoming, path, false);
        }
        finally { if (incoming != null && File.Exists(incoming)) File.Delete(incoming); }
    }
}
