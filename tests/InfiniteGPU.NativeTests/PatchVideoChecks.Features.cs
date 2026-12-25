using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines;
using InfiniteGPU.Pipelines.Runtime;

internal static partial class PatchVideoChecks
{
    // Keep comparisons of long video features bounded to two rows. The generation
    // harness already verifies the full rectangular shape and file digest.
    private static async Task CompareFeaturesAsync(string reference, string result, CancellationToken ct)
    {
        await using var a = File.OpenRead(reference);
        await using var b = File.OpenRead(result);
        var error = new ActivationError();
        await using var actual = JsonSerializer.DeserializeAsyncEnumerable<float[]>(b, cancellationToken: ct)
            .GetAsyncEnumerator(ct);
        int width = 0, rows = 0;
        await foreach (var row in JsonSerializer.DeserializeAsyncEnumerable<float[]>(a, cancellationToken: ct))
        {
            if (row is not { Length: > 0 } || rows > 0 && row.Length != width ||
                !await actual.MoveNextAsync() || actual.Current == null)
                throw new InvalidDataException("Feature shapes differ.");
            error.Add(row, actual.Current);
            width = row.Length;
            ++rows;
        }
        if (await actual.MoveNextAsync()) throw new InvalidDataException("Unexpected feature rows.");
        error.Verify(1e-4f);
        Console.WriteLine($"PASS compared {rows}×{width} finite video features.");
    }

    private static async Task VerifyFeatureRoute(DirectoryInfo path, PipelineJob original, byte[] input,
        PipelineBundle source, HubClient hub, HubReadPolicy policy, CancellationToken ct)
    {
        const string task = "video-feature-extraction";
        var job = original with { Pipeline = task };
        var selected = source.ForTask(task, 1);
        AssignmentChecks.Verify(source, task, selected);
        var model = selected.Network!;
        var clip = model.PatchVideo!;
        var main = source.Network!.PatchVideo!;
        Require(clip == main.Features() && clip.Classes == 0 && clip.Grid is not { PoolLayers: > 0 } &&
            source.ForCatalog().ForTask(task, 1).Network == model &&
            selected.ForTask(original.Pipeline, 1).Network == source.Network, "Unexpected video feature geometry.");
        var reference = FeatureMatrixOutputChecks.Inline(
            PipelineRunner.Run(path.FullName, new(1, new(job, [])), ct), path.FullName);
        var root = path.CreateSubdirectory("features");
        string Local(string part) => root.CreateSubdirectory(part).FullName;
        var limits = job.Limits!;
        var memory = clip.Workspace(limits.PrefillChunkTokens, input.Length, limits.SourcePixels, true);
        var stages = PipelinePlanner.PlaceBlocks(selected.Layout!, 256L << 20, long.MaxValue, clip.Blocks, clip.Blocks,
            memory, false).Select(s => new PipelineStage(s.Range.Start, s.Range.Count, s.MemoryBytes, s.DownloadBytes)).ToArray();
        var chain = new OfflineStageChain(job, [], stages, 1, 1, false, Local,
            folder => File.WriteAllBytes(Path.Combine(folder, "input.video"), input));
        long bytes = 0;
        for (int i = 0; i < stages.Length; i++)
        {
            var range = new LayerRange(i, 1);
            var folder = Local($"weights-stage-{i}");
            // Same numeric range on both routes. A classifier may have extra weights at
            // the normalization boundary, while earlier layers must be reusable.
            if (i == 0 || i + 1 == stages.Length)
            {
                string cache = Local("cache");
                await Load(source, Local($"base-{i}"));
                bool hit = await Load(selected, folder) == 0;
                Require(hit == (i == 0 || clip.NoOutputNorm), "A video head crossed a cache boundary.");

                Task<long> Load(PipelineBundle bundle, string destination) =>
                    TensorCache.StagePipelineAsync(cache, 128L << 20, bundle, range, destination,
                        cancel => hub.MaterializeAsync(bundle, range, policy, destination, cancel), ct);
            }
            else await hub.MaterializeAsync(selected, range, policy, folder, ct);
            var actual = new SafeTensorArchive(folder);
            foreach (var t in actual.Tensors)
            {
                Require(model.Includes(t.Name, range) && !t.Name.StartsWith("classifier.", StringComparison.Ordinal) &&
                    !t.Name.StartsWith("fc_norm.", StringComparison.Ordinal) && !t.Name.StartsWith("pooler.", StringComparison.Ordinal),
                    $"A feature request selected a classifier tensor: {t.Name}");
                bytes += t.Length;
            }
            var result = chain.Run(i, folder, false, ct, archive: actual);
            if (i + 1 != stages.Length) continue;
            var inline = FeatureMatrixOutputChecks.Inline(result, Local($"stage-{i}-0"));
            Require(inline.Json is { } split && reference.Json is { } direct && JsonElement.DeepEquals(split, direct),
                "Feature-only slicing changed the video tensor.");
        }
        long full = source.Layout!.Blocks.Sum(s => s.Transfer);
        Require(bytes < full && bytes == selected.Layout!.Blocks.Sum(s => s.Transfer), "No classifier weights were excluded.");
        Console.WriteLine($"PASS {clip.Attention} feature route, {stages.Length}/{main.Blocks} blocks, " +
            $"{bytes}/{full} B, identical dense and staged features.");
    }
}
