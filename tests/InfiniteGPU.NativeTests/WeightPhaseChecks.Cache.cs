using System.Diagnostics;
using System.Security.Cryptography;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;

internal static partial class WeightPhaseChecks
{
    // Use real model data with a local Hub transport. Alternate execution order to avoid
    // always warming the file system cache on the same measurement. Hashing is timed separately.
    internal static async Task StageCacheAsync(string path, int first, int layers, int[] readers, CancellationToken ct)
    {
        if (readers.Length == 0) readers = [1, 3, 3, 1];
        using var hub = new HubClient(Snapshot(path));
        var revision = await hub.ResolveAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct);
        var config = revision.Config;
        int context = Math.Min(16, config.MaxPositionEmbeddings);
        var job = new Workload(context, Math.Min(8, context), SourceWeightBytes: config.SourceWeightBytes,
            ReturnToEmbedding: config.Shape.Tied, InferenceOnly: true) { StreamWeights = true };
        var definition = new StageDefinition(config, job, new(first, layers));
        var manifest = await hub.ReadManifestAsync(revision, definition, ct);
        long total = manifest.Weights.Sum(t => t.Slice.Length);

        var root = Directory.CreateTempSubdirectory("InfiniteGPU-StageCache-");
        try
        {
            using var cache = new TensorCache(root.CreateSubdirectory("weights").FullName, checked(3 * total + (8L << 20)));
            using var process = Process.GetCurrentProcess();
            var directory = root.CreateSubdirectory("worker").FullName;
            byte[]? witness = null;
            foreach (int count in new[] { 1 }.Concat(readers))
            {
                ct.ThrowIfCancellationRequested();
                bool cold = witness == null;
                long last = 0;
                var cpu = process.TotalProcessorTime;
                var start = Stopwatch.GetTimestamp();
                var transfer = await cache.StageHubAsync(hub, manifest, definition.PeakBytes, directory, ct,
                    connections: count, progress: bytes =>
                    {
                        if (bytes < last || bytes > total) throw new InvalidDataException("Invalid progress.");
                        last = bytes;
                    });
                var elapsed = Stopwatch.GetElapsedTime(start);
                cpu = process.TotalProcessorTime - cpu;
                if (transfer.DownloadedBytes != (cold ? total : 0) || transfer.AssignedBytes != total || last != total)
                    throw new InvalidDataException("Unexpected cached transfer.");
                string file = Path.Combine(directory, "model.safetensors");
                await using (var stream = File.OpenRead(file))
                {
                    var digest = await SHA256.HashDataAsync(stream, ct);
                    witness ??= digest;
                    if (!digest.AsSpan().SequenceEqual(witness)) throw new InvalidDataException("Mismatched archive.");
                }
                File.Delete(file);
                Console.WriteLine($"{(cold ? "cold" : "warm")} readers={count} tensors={manifest.Weights.Length} " +
                    $"bytes={total} wall={elapsed.TotalSeconds:F4}s cpu={cpu.TotalSeconds:F4}s " +
                    $"rate={total / 1048576d / elapsed.TotalSeconds:F1} MiB/s peak={process.PeakWorkingSet64 / 1048576d:F1} MiB");
            }
            Console.WriteLine($"PASS {readers.Length} warm passes without extra requests, identical staged archives.");
        }
        finally { root.Delete(true); }
    }
}
