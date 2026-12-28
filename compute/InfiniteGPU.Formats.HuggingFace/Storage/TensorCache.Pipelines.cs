using System.Security.Cryptography;
using System.Text;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Storage;

public sealed partial class TensorCache
{
    // Serialise concurrent requests for the same public checkpoint range in this process only.
    // The global cache lock is never held across a network request or model execution.
    private static readonly SemaphoreSlim[] StageLocks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1)).ToArray();

    /// <summary>Copy verified public files into a fresh sandbox. Cache paths are never exposed to a worker.</summary>
    public static async Task<long> StagePipelineAsync(string cacheDirectory, long capacity, PipelineBundle bundle,
        LayerRange range, string directory, Func<CancellationToken, Task<long>> download, CancellationToken ct)
    {
        if (capacity <= 0) return await download(ct);
        var files = HubClient.StageFiles(bundle, range);
        var path = bundle.Network?.Hybrid is { } hybrid ? $"{hybrid.Task}/{hybrid.Feedback}/" : "";
        // Removing the optional tower renumbers the text blocks. Compact files from
        // the two paths can have the same names, range and unknown length on disk.
        if (bundle.Network?.Gated is { VisionConfig: null } && bundle.Supports("image-text-to-text"))
            path = "text-generation/";
        if (bundle.Network?.SpeechCacheKey(range) is { } task) path = task + "/";
        // Text generation omits the VAE encoder held by the reference-image stage.
        // The compact archive otherwise has the same placeholder name and unknown length.
        if (range.Start == 0 && bundle.Network is { Family: PipelineFamily.Diffusion })
            path = bundle.Network.TextConditionOnly ? "text-only/" : "conditioned/";
        // A resumed solver inserts one block before the decoder. A legacy lease can
        // ask for the same range and filenames while requiring different weights.
        if (bundle.Network?.Denoising is { ExpertPartitionVersion: int version } route && range.End > route.Denoise)
            path += FormattableString.Invariant($"experts/{version}/");
        // A final normalization and a classifier can occupy the same interval.
        // Earlier ranges are identical and should still share their cached files.
        if (bundle.Network?.PatchVideo is { Classes: 0, NoOutputNorm: false } video &&
            range.End == video.Blocks && bundle.Supports("video-classification"))
            path = "video-feature-extraction/";
        if (bundle.Network?.RemovedImageHead is { } block && range.End > block)
            path = "image-feature-extraction/";
        if (bundle.Network?.Pyramid is { } pyramid && range.End == bundle.Network.Blocks &&
            bundle.Supports("image-segmentation") && bundle.Supports("image-classification"))
        {
            if (pyramid is { Fusion: > 0, ClassificationChannels: 0 }) path = "image-segmentation/";
            if (pyramid is { Fusion: 0, ClassificationChannels: > 0 }) path = "image-classification/";
        }
        if (range.Section is { } s)
            path += FormattableString.Invariant($"section/{s.Attention}/{s.First}/{s.Count}/{s.Total}/");
        foreach (var pin in bundle.ComponentPins.OrderBy(p => p.Key, StringComparer.Ordinal))
            path += $"base/{pin.Key}={pin.Value}/";
        if (bundle.Adapter != null)
            path += $"adapter/{ComponentSelection.Key(bundle.ComponentPins, bundle.Adapter)}/";
        if (PipelineFile.RequiresZip64Reader(bundle.Files)) path += WideTorchVersion + "/";
        var key = $"{PipelineBundle.Runtime}/{bundle.Repository}@{bundle.Revision}/{path}{range.Start}+{range.Count}/" +
            string.Join('/', files.Select(f => $"{f.Name}={f.Bytes}:{f.Digest}"));
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        var index = Convert.ToHexString(hash) + ".pipeline";
        var gate = StageLocks[hash[0] % StageLocks.Length];
        await gate.WaitAsync(ct);
        try
        {
            if (await TryRestoreAsync(cacheDirectory, capacity, index, directory, files, ct)) return 0;
            long bytes = await download(ct);
            if (bytes <= capacity)
            {
                try
                {
                    using var cache = new TensorCache(cacheDirectory, capacity);
                    await cache.RememberAsync(index, directory, files, ct);
                }
                catch (Exception e) when (IsCacheMiss(e)) { /* Busy or full cache. Keep the validated download. */ }
            }
            return bytes;
        }
        finally { gate.Release(); }
    }

    private static async Task<bool> TryRestoreAsync(string cacheDirectory, long capacity, string index, string directory,
        PipelineFile[] files, CancellationToken ct)
    {
        var created = new List<string>();
        bool complete = false;
        try
        {
            using var cache = new TensorCache(cacheDirectory, capacity);
            var manifest = new FileInfo(Path.Combine(cache._directory, index));
            int length = checked((files.Length + 1) * SHA256.HashSizeInBytes);
            if (!manifest.Exists || !Regular(manifest) || manifest.Length != length || length > capacity) return false;
            var bytes = await File.ReadAllBytesAsync(manifest.FullName, ct);
            if (bytes.Length != length || !ValidDigest(bytes)) return false;
            long total = length;
            for (int i = 0; i < files.Length; i++)
            {
                var file = files[i];
                var digest = Convert.ToHexString(bytes.AsSpan((i + 1) * SHA256.HashSizeInBytes, SHA256.HashSizeInBytes));
                if (file.Digest != null && !digest.Equals(file.Digest, StringComparison.OrdinalIgnoreCase)) return false;
                var source = new FileInfo(cache.TensorPath(digest));
                if (!source.Exists || !Regular(source) || source.Length <= 0 ||
                    file.Bytes > 0 && file.Bytes != source.Length || (total = checked(total + source.Length)) > capacity)
                    return false;
                string path = Path.Combine(directory, file.Name);
                await using var target = CreateOutput(path);
                created.Add(path);
                var actual = await CopyWithHashAsync(source.FullName, target, ct);
                if (Convert.ToHexString(actual) != digest)
                {
                    source.Delete();
                    return false;
                }
                source.LastWriteTimeUtc = DateTime.UtcNow;
            }
            manifest.LastWriteTimeUtc = DateTime.UtcNow;
            complete = true;
            return true;
        }
        catch (Exception e) when (IsCacheMiss(e)) { return false; }
        finally
        {
            if (!complete) foreach (var path in created) File.Delete(path);
        }
    }

    private async Task RememberAsync(string index, string directory, PipelineFile[] files, CancellationToken ct)
    {
        // The index contains only binary digests in the independently pinned file order. No paths or request data.
        var bytes = new byte[checked((files.Length + 1) * SHA256.HashSizeInBytes)];
        var inputs = files.Select(f => new FileInfo(Path.Combine(directory, f.Name))).ToArray();
        long needed = checked(inputs.Sum(f => f.Length) + bytes.Length);
        if (needed > _limit || inputs.Any(f => !Regular(f) || f.Length <= 0)) return;
        TrimPipelineFiles(_limit - needed);
        string temporary = Path.Combine(_directory, index + "." + Guid.NewGuid().ToString("N") + ".incoming");
        try
        {
            for (int i = 0; i < files.Length; i++)
            {
                byte[] hash;
                await using (var stream = CreateOutput(temporary))
                    hash = await CopyWithHashAsync(inputs[i].FullName, stream, ct);
                string digest = Convert.ToHexString(hash);
                if (files[i].Digest is { } expected && !digest.Equals(expected, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Staged model digest mismatch.");
                hash.CopyTo(bytes, (i + 1) * SHA256.HashSizeInBytes);
                File.Move(temporary, TensorPath(digest), true);
            }
            SHA256.HashData(bytes.AsSpan(SHA256.HashSizeInBytes), bytes.AsSpan(0, SHA256.HashSizeInBytes));
            await using (var stream = CreateOutput(temporary)) await stream.WriteAsync(bytes, ct);
            File.Move(temporary, Path.Combine(_directory, index), true);
        }
        finally { File.Delete(temporary); }
    }

    private static bool ValidDigest(byte[] bytes) =>
        SHA256.HashData(bytes.AsSpan(SHA256.HashSizeInBytes)).AsSpan().SequenceEqual(bytes.AsSpan(0, SHA256.HashSizeInBytes));

    private IEnumerable<FileInfo> PipelineIndexes() => new DirectoryInfo(_directory).EnumerateFiles("*.pipeline")
        .Where(f => Regular(f) && WeightDescriptor.ValidKey(Path.GetFileNameWithoutExtension(f.Name)));

    private void TrimPipelineFiles(long limit)
    {
        var files = Files().Concat(PipelineIndexes()).OrderBy(f => f.LastWriteTimeUtc).ToArray();
        long bytes = files.Sum(f => f.Length);
        foreach (var file in files)
        {
            if (bytes <= limit) break;
            bytes -= file.Length;
            file.Delete();
        }
    }

    private static FileStream CreateOutput(string path, bool scratch = false) => new(path, FileMode.CreateNew,
        scratch ? FileAccess.ReadWrite : FileAccess.Write, FileShare.None, 1,
        FileOptions.Asynchronous | (scratch ? FileOptions.RandomAccess : FileOptions.SequentialScan));

}
