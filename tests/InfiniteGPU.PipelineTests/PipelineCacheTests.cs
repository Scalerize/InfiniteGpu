using System.Security.Cryptography;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;

internal static class PipelineCacheTests
{
    internal static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-CacheTests-");
        try { await CheckAsync(root); }
        finally { root.Delete(true); }
        Console.WriteLine("PASS pipeline cache hits, concurrency, corrupted entries, isolation and shared disk budget.");
    }

    private static async Task CheckAsync(DirectoryInfo root)
    {
        const int capacity = 4096;
        string cache = root.CreateSubdirectory("cache").FullName;
        var weights = RandomNumberGenerator.GetBytes(3072);
        var config = "{}"u8.ToArray();
        var bundle = new PipelineBundle("test/checkpoint", new string('1', 40), "text-to-audio", "vits", "mit",
            [new("config.json", "config.json", config.Length, null),
             new("model.safetensors", "model.safetensors", 6000, null)])
        { Network = new(PipelineFamily.Vits, 2, 8, 24, 2, 1024) };
        int downloads = 0;
        async Task<long> RunAsync(int first, long budget = capacity, CancellationToken ct = default)
        {
            var directory = root.CreateSubdirectory(Guid.NewGuid().ToString("N")).FullName;
            string settings = Path.Combine(directory, "config.json");
            string checkpoint = Path.Combine(directory, "model.safetensors");
            string userData = Path.Combine(directory, "input.audio");
            await File.WriteAllTextAsync(userData, Guid.NewGuid().ToString(), ct);
            long downloaded = await TensorCache.StagePipelineAsync(cache, budget, bundle, new(first, 1),
                directory, async token =>
                {
                    Interlocked.Increment(ref downloads);
                    await Task.Yield();
                    if (File.Exists(settings) || File.Exists(checkpoint)) throw new InvalidDataException("Partial cache hit.");
                    await File.WriteAllBytesAsync(settings, config, token);
                    await File.WriteAllBytesAsync(checkpoint, weights, token);
                    return config.Length + weights.Length;
                }, ct);
            if (!(await File.ReadAllBytesAsync(settings, ct)).SequenceEqual(config) ||
                !(await File.ReadAllBytesAsync(checkpoint, ct)).SequenceEqual(weights))
                throw new InvalidDataException("Unexpected file after restore.");
            // The sandbox must receive a copy, never a hard link into shared cache state.
            await File.WriteAllTextAsync(checkpoint, "changed", ct);
            return downloaded;
        }

        var concurrent = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => RunAsync(0)));
        if (concurrent.Count(n => n > 0) != 1 || downloads != 1) throw new InvalidDataException("Duplicate download.");
        FileInfo[] Data() => new DirectoryInfo(cache).GetFiles("*.tensor");
        if (Data().Length != 2) throw new InvalidDataException("Unexpected private data in cache.");
        await File.WriteAllBytesAsync(Data().Single(f => f.Length == weights.Length).FullName, new byte[weights.Length]);
        if (await RunAsync(0) == 0 || await RunAsync(0) != 0) throw new InvalidDataException("Stale corrupt entry.");
        var index = Directory.GetFiles(cache, "*.pipeline").Single();
        var invalid = await File.ReadAllBytesAsync(index);
        invalid[^1] ^= 1;
        await File.WriteAllBytesAsync(index, invalid);
        if (await RunAsync(0) == 0 || await RunAsync(1) == 0 || await RunAsync(1) != 0)
            throw new InvalidDataException("Corrupt index or cache collision.");
        using (var locked = new TensorCache(cache, capacity))
            if (await RunAsync(1) == 0) throw new InvalidDataException("Unexpected use of locked cache.");
        if (new DirectoryInfo(cache).GetFiles().Sum(f => f.Length) > capacity) throw new InvalidDataException("Cache overflow.");
        using (var resized = new TensorCache(cache, 0)) resized.TrimToLimit();
        if (Data().Length > 0 || Directory.GetFiles(cache, "*.pipeline").Length > 0 ||
            await RunAsync(0, 1) == 0 || await RunAsync(0, 1) == 0 || Data().Length > 0)
            throw new InvalidDataException("Cache limit ignored.");
    }
}
