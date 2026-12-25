using System.Diagnostics;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;

internal static partial class MediaPromptChecks
{
    // Use the full geometry with only a checked prefix of real layers available over local HTTP.
    // The test cache can keep the private archive and just one interior layer.
    internal static async Task PartialCacheAsync(string source, string headers, string task,
        string checkpoint, int layers, CancellationToken ct)
    {
        var (_, config, _) = Inspect(source, headers, task);
        if (layers < 2 || layers >= config.NumHiddenLayers) throw new ArgumentOutOfRangeException(nameof(layers));
        using var hub = new HubClient(new RepositoryFixture(checkpoint));
        var local = await hub.ResolveAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct);
        var revision = local with { Config = config };
        int context = Math.Min(128, config.MaxPositionEmbeddings);
        var work = new Workload(context, context, InferenceOnly: true, SourceWeightBytes: config.SourceWeightBytes);
        var definition = new StageDefinition(config, work, new(0, layers));
        var manifest = await hub.ReadManifestAsync(revision, definition, ct);
        long total = manifest.Weights.Sum(t => t.Slice.Length);
        long extra = PipelinePlanner.StoredBytes(config.Shape, work, new(1, 1));
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-Selective-");
        try
        {
            string root = temp.CreateSubdirectory("cache").FullName;
            string stage = temp.CreateSubdirectory("private").FullName;
            using var cache = new TensorCache(root, checked(total + extra));
            for (int pass = 0; pass <= 1; pass++)
            {
                var timer = Stopwatch.StartNew();
                var result = await cache.StageHubAsync(hub, manifest, definition.PeakBytes, stage, ct);
                var elapsed = timer.Elapsed.TotalSeconds;
                var profile = new DirectoryInfo(root).EnumerateFiles("*.provider").Single();
                var known = TensorCache.ProviderInventory(root, ct: ct).Single();
                long retained = new DirectoryInfo(root).EnumerateFiles("*.tensor").Sum(f => f.Length);
                var archive = new SafeTensorArchive(stage);
                if (known.Layers.Start <= 0 || known.Layers.Count != 1 || known.Layers.End > layers ||
                    known.StoredBytes != extra || retained > extra || result.AssignedBytes != total ||
                    (pass == 0 ? result.ReusedBytes != 0 : result.ReusedBytes < extra) ||
                    archive.Tensors.Count != manifest.Weights.Length ||
                    Directory.EnumerateFiles(root, "*.incoming").Any())
                    throw new InvalidDataException("A partial cache advertised missing layers or exceeded its budget.");
                Console.WriteLine($"pass {pass}, {elapsed:F3}s, {result.DownloadedBytes} transferred, " +
                    $"{result.ReusedBytes} reused, {retained}/{extra}B stored, profile {profile.Length}B, " +
                    $"contiguous [{known.Layers.Start},{known.Layers.End}) of {config.NumHiddenLayers} layers.");
                File.Delete(Path.Combine(stage, "model.safetensors"));
            }
            Console.WriteLine($"PASS {manifest.Weights.Length} tensors, {total}B, one advertised interior layer.");
        }
        finally { temp.Delete(true); }
    }
}
