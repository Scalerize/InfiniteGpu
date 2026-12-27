using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services;

internal static partial class CacheChecks
{
    private static async Task VerifyIsolationAsync(string path, CancellationToken ct)
    {
        static void Check(bool success)
        {
            if (!success) throw new InvalidOperationException("The desktop cache crossed a provider or API boundary.");
        }
        static string Stage() => ArtifactReference.Create(Guid.NewGuid(), Guid.NewGuid(),
            TaskUploadFileType.PlanStage, "stage-1", "onnx");
        static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
        var settings = new ExecutionSettings { MaxCacheMiB = 1, MaxArtifactMiB = 2, MaxCachedModels = 64 };
        var cache = new ModelCacheService(settings, path);
        string uri = Stage();
        string source = ArtifactReference.Create(Guid.NewGuid(), Guid.NewGuid(), TaskUploadFileType.Model, "model", "onnx");
        byte[] bytes = [21, 22, 23, 24];
        string hash = Digest(bytes);
        string obj = Path.Combine(path, hash + ".onnx");
        string old = Path.Combine(path, Digest(Encoding.UTF8.GetBytes(uri)) + ".meta");
        await File.WriteAllBytesAsync(obj, bytes, ct);
        await File.WriteAllBytesAsync(old, JsonSerializer.SerializeToUtf8Bytes(
            new { Reference = uri, Digest = hash, Length = bytes.Length, Accessed = 1L }), ct);
        cache.Initialize();
        Check(!File.Exists(old) && !File.Exists(obj) && cache.GetCachedModelUrls().Count == 0);

        int reads = 0;
        Task<byte[]> Fetch(string _, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            ++reads;
            return Task.FromResult(bytes);
        }
        async Task Denied(string reference, string? provider = Provider, bool signed = true)
        {
            try
            {
                await cache.GetOrFetchAsync(reference, signed ? hash : null, (_, _) =>
                    throw new UnauthorizedAccessException(), ct, provider: provider);
                throw new InvalidOperationException("An unauthorized read recovered another provider's program.");
            }
            catch (UnauthorizedAccessException) { }
        }

        // A missing session can neither hydrate an entry nor advertise a previous one.
        await cache.GetOrFetchAsync(uri, hash, Fetch, ct, provider: Provider);
        Check(reads == 1 && !File.Exists(obj));
        cache.UseAccount(Service, Provider);
        await cache.GetOrFetchAsync(uri, hash, Fetch, ct, provider: Provider);
        await cache.GetOrFetchAsync(uri, hash, Fetch, ct, provider: Provider);
        await cache.GetOrFetchAsync(source, null, Fetch, ct);
        Check(reads == 3 && cache.GetCachedModelUrls().Contains(uri));
        await Denied(uri, null);
        await Denied(uri, "provider-B");
        await Denied(uri, signed: false);
        cache.UseAccount();
        Check(cache.GetCachedModelUrls().Count == 0);
        await Denied(uri);
        await Denied(source, signed: false);
        cache.UseAccount(new Uri("https://another-api.example.invalid/"), Provider);
        Check(!cache.GetCachedModelUrls().Contains(uri));
        await Denied(uri);
        await Denied(source, signed: false);
        cache.UseAccount(Service, "provider-B");
        Check(!cache.GetCachedModelUrls().Contains(uri) && !cache.GetCachedModelUrls().Contains(source));
        await Denied(uri, "provider-B");
        await cache.GetOrFetchAsync(uri, hash, Fetch, ct, provider: "provider-B");
        Check(reads == 4 && cache.GetCachedModelUrls().Contains(uri));

        // Reopening the cache hides both owners until the session is verified.
        cache = new ModelCacheService(settings, path);
        cache.Initialize();
        Check(cache.GetCachedModelUrls().Count == 0);
        cache.UseAccount(Service, Provider);
        await cache.GetOrFetchAsync(uri, hash, Fetch, ct, provider: Provider);
        await cache.GetOrFetchAsync(source, null, Fetch, ct);
        Check(reads == 4 && File.Exists(obj));
        foreach (var file in Directory.EnumerateFiles(path, "*.meta"))
        {
            string body = await File.ReadAllTextAsync(file, ct);
            Check(!body.Contains(Provider) && !body.Contains("provider-B") && !body.Contains(Service.Host));
        }

        string stale = Stage();
        try
        {
            await cache.GetOrFetchAsync(stale, hash, (_, _) =>
            {
                cache.UseAccount();
                return Task.FromResult(bytes);
            }, ct, provider: Provider);
            throw new InvalidOperationException("A previous session published its result after logout.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        cache.UseAccount(Service, Provider);
        await Denied(stale);
        byte[] updated = [31, 32, 33, 34];
        await cache.GetOrFetchAsync(uri, Digest(updated), (_, _) => Task.FromResult(updated), ct, provider: Provider);
        await Denied(uri);
        cache.UseAccount(Service, "provider-B");
        await cache.GetOrFetchAsync(uri, hash, Fetch, ct, provider: "provider-B");
        Check(reads == 4);
        Console.WriteLine("PASS verified account isolation, API binding, logout, legacy records, digest replacement and cache hints.");
    }
}
