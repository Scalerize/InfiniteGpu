using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines;
using InfiniteGPU.Pipelines.Runtime;
using SkiaSharp;

internal static partial class AxialImageChecks
{
    private static async Task VerifyFeatureRoute(DirectoryInfo path, string snapshot, string image, bool cache,
        CancellationToken ct, string task = "image-feature-extraction")
    {
        using var hub = new HubClient(new RepositoryFixture(snapshot));
        var policy = new HubReadPolicy();
        var source = await hub.MeasureAsync(await hub.InspectAsync(RepositoryFixture.Repository,
            RepositoryFixture.Revision, ct, policy), policy, ct);
        string primary = source.Supports("image-segmentation") ? "image-segmentation" :
            source.Supports("image-classification") ? "image-classification" : "image-feature-extraction";
        if (primary == "image-feature-extraction" && source.Network?.Pyramid == null) return;
        var selected = source.ForTask(task, 1);
        AssignmentChecks.Verify(source, task, selected);
        var full = source.Network!;
        var model = selected.Network!;
        Require(selected.ForTask(primary, 1).Network == source.ForTask(primary, 1).Network &&
            source.ForCatalog().ForTask(task, 1).Network == model &&
            model.Blocks <= full.Blocks && model.Blocks >= full.Blocks - 1, "Invalid image feature path.");
        long Total(PipelineBundle bundle) => bundle.Layout!.Blocks.Sum(s => s.Transfer) + bundle.Layout.Shared.Transfer;
        if (primary != "image-feature-extraction" && task == "image-feature-extraction")
            Require(Total(selected) < Total(source), "No final projection was removed.");

        string Local(string part) => path.CreateSubdirectory(part).FullName;
        void Prepare(string work) => File.Copy(image, Path.Combine(work, "input.image"));
        var imageSize = SKBitmap.DecodeBounds(image);
        var limits = new PipelineRuntimeLimits
        {
            PrefillChunkTokens = model.Pyramid == null ? full.Positions : cache ? 3 : 256,
            InputPixels = checked(imageSize.Height * imageSize.Width)
        };
        long[]? memory = model.Pyramid?.Workspace(limits.SourcePixels, new FileInfo(image).Length, limits.PrefillChunkTokens);
        var job = new PipelineJob(source.Repository, source.Revision, task, source.Bytes, [], [], 1, PipelineBundle.Runtime, limits);
        string reference = Local("reference");
        Prepare(reference);
        await hub.MaterializeAsync(source, new(0, full.Blocks), policy, Local("reference/model"), ct);
        var expected = PipelineRunner.Run(reference, new(1, new(job, [])), ct);
        int count = cache ? model.Blocks : Math.Min(3, model.Blocks);
        var stages = PipelinePlanner.PlaceBlocks(selected.Layout!, 256L << 20, long.MaxValue, count, count,
            memory ?? new long[model.Blocks], false).Select(s => new PipelineStage(s.Range.Start, s.Range.Count,
                s.MemoryBytes, s.DownloadBytes)).ToArray();
        var chain = new OfflineStageChain(job, [], stages, 1, 1, false, Local, Prepare);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        long bytes = 0;
        for (int i = 0; i < stages.Length; i++)
        {
            var range = new LayerRange(stages[i].First, stages[i].Count);
            var folder = Local($"weights-stage-{i}");
            if (cache && (i == 0 || i + 1 == stages.Length))
            {
                string directory = Local("cache");
                await Load(source, Local($"base-{i}"));
                bool hit = await Load(selected, folder) == 0;
                Require(hit == (range.End < full.Blocks || model == full), "The cache confused image outputs.");

                Task<long> Load(PipelineBundle bundle, string destination) =>
                    TensorCache.StagePipelineAsync(directory, 128L << 20, bundle, range, destination,
                        cancel => hub.MaterializeAsync(bundle, range, policy, destination, cancel), ct);
            }
            else await hub.MaterializeAsync(selected, range, policy, folder, ct);
            var archive = new SafeTensorArchive(folder);
            foreach (var t in archive.Tensors)
            {
                Require(model.Includes(t.Name, range) &&
                    (task == "image-classification" || !t.Name.StartsWith("classifier.", StringComparison.Ordinal)) &&
                    (task == "image-segmentation" || !t.Name.StartsWith("decode_head.", StringComparison.Ordinal) &&
                        !t.Name.StartsWith("mobile.mask.", StringComparison.Ordinal)) &&
                    (task != "image-feature-extraction" || !t.Name.Contains("classifier.", StringComparison.Ordinal)),
                    $"Unexpected image weight {t.Name}.");
                if (seen.Add(t.Name)) bytes += t.Length;
            }
            var actual = chain.Run(i, folder, false, ct, archive: archive);
            if (i + 1 < stages.Length) continue;
            if (actual.Format != null && actual.Format == expected.Format)
            {
                using var first = File.OpenRead(Path.Combine(reference, "result.bin"));
                using var last = File.OpenRead(Path.Combine(Local($"stage-{i}-0"), "result.bin"));
                Require(SHA256.HashData(first).AsSpan().SequenceEqual(SHA256.HashData(last)), "Image feature file changed.");
            }
            else Require(actual.Json is { } split && expected.Json is { } direct && JsonElement.DeepEquals(split, direct),
                "Feature-only slicing changed the image tensor.");
        }
        Require(bytes == Total(selected), "Incorrect image feature assignment.");
        if (model.Pyramid is { } pyramid)
        {
            Require(memory?.Length == model.Blocks && memory.All(x => x > 0) &&
                chain.ActivationBytes == stages.Sum(s => pyramid.TransferBytes(s.First + s.Count - 1)),
                "Pyramid activation bytes disagree with the plan.");
        }
        Console.WriteLine($"PASS {source.Architecture} {task}, {model.Blocks}/{full.Blocks} blocks, " +
            $"{bytes}/{Total(source)} B, {chain.ActivationBytes} B IGPA over {count} stages, identical output.");
    }

    private static async Task VerifyPyramids(DirectoryInfo work, string image, CancellationToken ct)
    {
        foreach (bool grouped in new[] { false, true })
        foreach (bool segmentation in new[] { false, true })
        foreach (bool classification in new[] { false, true })
        {
            var path = work.CreateSubdirectory($"pyramid-{grouped}-{segmentation}-{classification}");
            string source = path.CreateSubdirectory("source").FullName;
            new ImageClassificationFixture().Pyramid(source, grouped, segmentation, classification);
            await VerifyFeatureRoute(path.CreateSubdirectory("features"), source, image, true, ct);
            if (segmentation)
                await VerifyFeatureRoute(path.CreateSubdirectory("mask"), source, image, true, ct, "image-segmentation");
            if (classification)
                await VerifyFeatureRoute(path.CreateSubdirectory("label"), source, image, true, ct, "image-classification");
        }
    }
}
