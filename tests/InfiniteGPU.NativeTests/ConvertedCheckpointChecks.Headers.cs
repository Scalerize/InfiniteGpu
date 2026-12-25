using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Contracts.Models;

internal static partial class ConvertedCheckpointChecks
{
    internal static async Task HeadersAsync(string[] paths)
    {
        foreach (var path in paths)
        {
            using var trace = new Trace(new RepositoryFixture(path));
            using var hub = new HubClient(trace);
            var baseline = await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, default);
            var weights = baseline.Index ?? throw new InvalidDataException("A bound checkpoint is required.");
            long bytes = trace.Bytes;
            int requests = trace.GetRequests();
            Require(requests > 0, "No checkpoint metadata calls observed.");
            var probing = new HubReadPolicy { LegacyProbeBytes = 64 << 10 };
            var indexed = await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, default, probing);
            long extra = trace.Bytes - bytes;
            int grouped = trace.GetRequests();
            Require(extra >= 0 && extra <= probing.LegacyProbeBytes && grouped <= requests,
                "Catalog coalescing increased requests or exceeded the inspection allowance.");
            Require(JsonSerializer.Serialize(weights) == JsonSerializer.Serialize(indexed.Index),
                "Coalescing changed the index.");
            var catalog = indexed.ForCatalog();
            var spec = RoundTrip(new PipelineJob(catalog.Repository, catalog.Revision, catalog.Program!.Tasks.First(),
                catalog.Bytes, [], [], 1, PipelineBundle.Runtime) { CheckpointHeaders = catalog.CheckpointHeaders() });
            var headers = spec.CheckpointHeaders ?? throw new InvalidDataException("No pinned header.");
            var copy = await hub.InspectAsync(spec.Model, spec.Revision, default, probing.ForWorker(headers));
            Require(trace.GetRequests() == 0, "Worker rescanned remote headers.");
            Require(JsonSerializer.Serialize(weights) == JsonSerializer.Serialize(copy.Index),
                "Replaying the headers changed the index.");
            await CheckFallbackAsync(hub, spec, weights, trace);
            Console.WriteLine($"PASS {Path.GetFileName(Path.GetDirectoryName(path))} {weights.Length} tensors, " +
                $"{requests} -> {grouped} requests / {bytes} metadata + {extra} B, {headers.Values.Sum(h => h.Length)} packed, " +
                "0 repeated requests, corrupt cache rejected, uncached reads exact.");
        }
    }
}
