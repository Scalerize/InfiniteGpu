using System.Security.Cryptography;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services;

internal static partial class CacheChecks
{
    private static readonly Uri Service = new("https://api.example.invalid/");
    private const string Provider = "provider-A";

    private static ModelCacheService Verified(ExecutionSettings limits, string path)
    {
        var cache = new ModelCacheService(limits, path);
        cache.UseAccount(Service, Provider);
        return cache;
    }

    internal static async Task VerifyAsync(CancellationToken ct)
    {
        var path = Path.Combine(Path.GetTempPath(), $"InfiniteGPU-ModelCache-{Guid.NewGuid():N}");
        var limits = new ExecutionSettings { MaxCacheMiB = 1, MaxArtifactMiB = 2, MaxCachedModels = 3 };
        try
        {
            var cache = Verified(limits, path);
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

            var requests = Enumerable.Range(0, 12).Select(_ => cache.GetOrFetchAsync(a, correct, Fetch, ct, provider: Provider));
            var responses = await Task.WhenAll(requests);
            Check(downloads == 1 && responses.All(x => x.Bytes.SequenceEqual(payload)));
            await cache.GetOrFetchAsync(b, null, Fetch, ct);
            Check(Directory.GetFiles(path, "*.onnx").Length == 1 && cache.GetCachedModelUrls().Count == 2);
            var third = Model(TaskUploadFileType.Model);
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
            var reopened = Verified(limits, path);
            reopened.Initialize();
            var cold = downloads;
            await reopened.GetOrFetchAsync(a, correct, Fetch, ct, provider: Provider);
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
                await reopened.GetOrFetchAsync(stage, new string('0', 64), Fetch, ct, Expand, 3, provider: Provider);
                throw new InvalidOperationException("Expanded an unverified stage.");
            }
            catch (InvalidDataException) { }
            Check(expansions == 0);
            var expanded = await reopened.GetOrFetchAsync(stage, correct, Fetch, ct, Expand, 3, provider: Provider);
            var repeated = await Verified(limits, path).GetOrFetchAsync(stage, correct, Fetch, ct, Expand, 3, provider: Provider);
            Check(expansions == 1 && expanded.Bytes is [1, 2, 3] && repeated.Bytes.SequenceEqual(expanded.Bytes) &&
                expanded.Hash.SequenceEqual(SHA256.HashData(expanded.Bytes)) && repeated.Hash.SequenceEqual(expanded.Hash));
            await VerifyPinnedAsync(path, ct);
            await VerifyIsolationAsync(path, ct);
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

    private static async Task VerifyPinnedAsync(string path, CancellationToken ct)
    {
        var limits = new ExecutionSettings { MaxCacheMiB = 1, MaxArtifactMiB = 2, MaxCachedModels = 32 };
        int headers = 0, expansions = 0;
        var task = Guid.NewGuid();
        byte[] source = [7, 4], bytes = [16, 17, 18, 19];
        string digest = Convert.ToHexString(SHA256.HashData(source));
        var package = new OnnxPackageDto("test/weights", new string('b', 40), "captured.onnx",
            64, new string('c', 64), 100) { Captured = true };
        static string Stage(Guid taskId) =>
            ArtifactReference.Create(taskId, Guid.NewGuid(), TaskUploadFileType.PlanStage, "stage-0", "onnx");
        static void Check(bool success)
        {
            if (!success) throw new InvalidOperationException("The pinned cache lost an isolation or integrity constraint.");
        }
        Task<byte[]> Expand(byte[] header, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Check(header.SequenceEqual(source));
            expansions++;
            return Task.FromResult(bytes);
        }
        var cache = Verified(limits, path);
        async Task Read(string uri, OnnxPackageDto pin, int reads, int hydrations, string? provider = "provider-A")
        {
            var value = await cache.GetOrFetchAsync(uri, digest, (address, _) =>
            {
                Check(address == uri);
                headers++;
                return Task.FromResult(source);
            }, ct, Expand, bytes.Length, pin, provider);
            Check(value.Bytes.SequenceEqual(bytes) && headers == reads && expansions == hydrations);
        }

        await Read(Stage(task), package, 1, 1);
        var second = Stage(task);
        cache = Verified(limits, path);
        await Read(second, package, 2, 1);
        await Read(second, package, 2, 1);
        string denied = Stage(task);
        try
        {
            await cache.GetOrFetchAsync(denied, digest, (_, _) => throw new UnauthorizedAccessException(),
                ct, Expand, bytes.Length, package, "provider-A");
            throw new InvalidOperationException("An unauthorized reference reused another stage.");
        }
        catch (UnauthorizedAccessException) { }
        Check(!cache.GetCachedModelUrls().Contains(denied));
        try
        {
            await cache.GetOrFetchAsync(Stage(task), digest, (_, _) => Task.FromResult<byte[]>([0]),
                ct, Expand, bytes.Length, package, "provider-A");
            throw new InvalidOperationException("A fresh lease bypassed verification of the graph.");
        }
        catch (InvalidDataException) { }
        await File.WriteAllBytesAsync(Path.Combine(path, Convert.ToHexString(SHA256.HashData(bytes)) + ".onnx"),
            new byte[bytes.Length], ct);
        await Read(Stage(task), package, 3, 2);
        await Read(Stage(Guid.NewGuid()), package, 4, 3);
        await Read(Stage(task), package with { Revision = new string('d', 40) }, 5, 4);
        await Read(Stage(task), package with { WeightOrigins = ["test/adapter@" + new string('5', 40) + "/model"] }, 6, 5);
        await Read(Stage(task), package with { Digest = new string('7', 64) }, 7, 6);
        var owned = Stage(task);
        cache.UseAccount(Service, "provider-B");
        Check(!cache.GetCachedModelUrls().Contains(second));
        await Read(owned, package, 8, 7, "provider-B");
        cache.UseAccount(Service, Provider);
        Check(!cache.GetCachedModelUrls().Contains(owned));
        await Read(owned, package, 9, 7);
        var anonymous = Stage(task);
        await Read(anonymous, package, 10, 8, null);
        Check(!cache.GetCachedModelUrls().Contains(anonymous));

        // A public external-data stage can also change revisions without a
        // change to its lightweight ONNX descriptor. Rebind the same URL.
        var standard = package with { Captured = false, Digest = null };
        var external = Stage(task);
        await Read(external, standard, 11, 9);
        await Read(external, standard, 11, 9);
        standard = standard with { Revision = new string('8', 40) };
        await Read(external, standard, 12, 10);
        await Read(Stage(task), standard, 13, 11);
        var floating = Stage(task);
        await Read(floating, standard with { Revision = "main" }, 14, 12);
        Check(!cache.GetCachedModelUrls().Contains(floating));

        int checks = 0;
        var peers = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => cache.GetOrFetchAsync(
            Stage(task), digest, (_, _) =>
            {
                Interlocked.Increment(ref checks);
                return Task.FromResult(source);
            }, ct, (_, _) => throw new InvalidOperationException("A verified sibling was materialized twice."),
            bytes.Length, package, "provider-A")));
        Check(checks == 8 && peers.All(peer => peer.Bytes.SequenceEqual(bytes)));

        // A trainable weight changed in the compact graph. Its frozen base
        // and authorized provider match, but the cached executable is stale.
        byte[] next = [7, 5];
        var updated = await cache.GetOrFetchAsync(Stage(task), Convert.ToHexString(SHA256.HashData(next)),
            (_, _) => Task.FromResult(next), ct, (header, _) =>
            {
                Check(header.SequenceEqual(next));
                return Task.FromResult<byte[]>([16, 17, 18, 20]);
            }, bytes.Length, package, "provider-A");
        Check(updated.Bytes is [16, 17, 18, 20]);
        Console.WriteLine("PASS frozen stage reuse, checked header, provider, task, external revision, adapter origins, digest and corruption.");
    }
}
