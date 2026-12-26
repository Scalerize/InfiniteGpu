using System.Security.Cryptography;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services;

internal static class CacheChecks
{
    internal static async Task VerifyAsync(CancellationToken ct)
    {
        var path = Path.Combine(Path.GetTempPath(), $"InfiniteGPU-ModelCache-{Guid.NewGuid():N}");
        var limits = new ExecutionSettings { MaxCacheMiB = 1, MaxArtifactMiB = 2, MaxCachedModels = 3 };
        try
        {
            var cache = new ModelCacheService(limits, path);
            static string Model(TaskUploadFileType kind = TaskUploadFileType.PlanStage, string ext = "onnx") =>
                ArtifactReference.Create(Guid.NewGuid(), Guid.NewGuid(), kind, "stage-0", ext);
            static void Check(bool success)
            {
                if (!success) throw new InvalidOperationException("Cache invariant failed.");
            }
            int downloads = 0;
            var payload = new byte[600 * 1024];
            payload[0] = 9;
            var correct = Convert.ToHexString(SHA256.HashData(payload));
            var a = Model();
            var b = Model(TaskUploadFileType.Model);
            async Task<byte[]> Fetch(string reference, CancellationToken token)
            {
                Interlocked.Increment(ref downloads);
                await Task.Yield();
                token.ThrowIfCancellationRequested();
                return payload;
            }

            var requests = Enumerable.Range(0, 12).Select(_ => cache.GetOrFetchAsync(a, correct, Fetch, ct));
            var responses = await Task.WhenAll(requests);
            Check(downloads == 1 && responses.All(x => x.Bytes.SequenceEqual(payload)));
            await cache.GetOrFetchAsync(b, null, Fetch, ct);
            Check(Directory.GetFiles(path, "*.onnx").Length == 1 && cache.GetCachedModelUrls().Count == 2);
            var third = Model();
            try
            {
                await cache.GetOrFetchAsync(third, new string('0', 64), Fetch, ct);
                throw new InvalidOperationException("Accepted bad hash.");
            }
            catch (InvalidDataException) { }
            Check(!cache.GetCachedModelUrls().Contains(third));
            await cache.GetOrFetchAsync("https://example.invalid/x.onnx?sig=private", null, Fetch, ct);
            await cache.GetOrFetchAsync(Model(TaskUploadFileType.CheckpointShard, "ckpt"), null, Fetch, ct);
            Check(Directory.GetFiles(path, "*.meta").Length == 2);
            var reopened = new ModelCacheService(limits, path);
            reopened.Initialize();
            var cold = downloads;
            await reopened.GetOrFetchAsync(a, correct, Fetch, ct);
            Check(cold == downloads);
            await File.WriteAllBytesAsync(Directory.GetFiles(path, "*.onnx").Single(), new byte[payload.Length], ct);
            var healed = await reopened.GetOrFetchAsync(b, correct, Fetch, ct);
            Check(downloads == cold + 1 && healed.Bytes[0] == 9);
            await reopened.GetOrFetchAsync(third, null, (_, _) => Task.FromResult(new byte[700 * 1024]), ct);
            Check(reopened.GetCachedModelUrls().SequenceEqual([third]));
            Check(Directory.GetFiles(path, "*.onnx").Length == 1 && Directory.GetFiles(path, "*.part").Length == 0);
            string stage = Model();
            int expansions = 0;
            Task<byte[]> Expand(byte[] source, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                Check(source.SequenceEqual(payload));
                expansions++;
                return Task.FromResult<byte[]>([1, 2, 3]);
            }
            try
            {
                await reopened.GetOrFetchAsync(stage, new string('0', 64), Fetch, ct, Expand, 3);
                throw new InvalidOperationException("Expanded an unverified stage.");
            }
            catch (InvalidDataException) { }
            Check(expansions == 0);
            var expanded = await reopened.GetOrFetchAsync(stage, correct, Fetch, ct, Expand, 3);
            var repeated = await new ModelCacheService(limits, path).GetOrFetchAsync(stage, correct, Fetch, ct, Expand, 3);
            Check(expansions == 1 && expanded.Bytes is [1, 2, 3] && repeated.Bytes.SequenceEqual(expanded.Bytes) &&
                expanded.Hash.SequenceEqual(SHA256.HashData(expanded.Bytes)) && repeated.Hash.SequenceEqual(expanded.Hash));
            Console.WriteLine("PASS verified cache: 12 readers one fetch, deduplication, eviction, no SAS/checkpoints, corruption repaired.");
        }
        finally
        {
            if (Directory.Exists(path) && !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            {
                foreach (var file in Directory.EnumerateFiles(path))
                    if (Path.GetExtension(file) is ".meta" or ".onnx" or ".part") File.Delete(file);
                Directory.Delete(path, false);
            }
        }
    }
}
