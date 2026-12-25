using System.Buffers.Binary;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines;

internal static partial class TransferAudit
{
    // Classification and embedding can address the same numeric layer range.
    // They share the visual prefix but own different weights at the projection.
    private static async Task ValidateBridgeAsync(HubClient hub, PipelineBundle bundle, DirectoryInfo path,
        string source, Observer observer, CancellationToken ct)
    {
        var geometry = bundle.Network!.Contrastive!;
        var cache = path.CreateSubdirectory("cache");
        var policy = new HubReadPolicy();
        var files = bundle.Files.Where(HubClient.IsCheckpointSource).ToDictionary(f => f.Name);
        var all = bundle.Index!.Select(t => t with { File = files[t.File].Remote }).ToArray();
        var features = bundle.ForTask(geometry.FeatureTask, 1);
        var labels = bundle.ForTask(geometry.LabelTask, 1);
        await Stage(labels, new(0, 1), false);
        await Stage(features, new(0, 1), true);
        foreach (bool warm in new[] { false, true })
        {
            await Stage(labels, new(geometry.Bridge, 1), warm);
            await Stage(features, new(geometry.Bridge, 1), warm);
        }
        await Stage(features with { Index = null }, new(0, features.Network!.Blocks), false);

        async Task Stage(PipelineBundle route, LayerRange range, bool warm)
        {
            string directory = path.CreateSubdirectory(Guid.NewGuid().ToString("N")).FullName;
            long bytes = await TensorCache.StagePipelineAsync(cache.FullName, 32L << 20, route, range, directory,
                token => hub.MaterializeAsync(route, range, policy, directory, token), ct);
            var expected = all.Where(t => route.Network!.Includes(t.Name, range)).ToArray();
            VerifyArchive(new SafeTensorArchive(directory), expected, source);
            if (warm)
            {
                if (bytes != 0 || !observer.Empty) throw new InvalidDataException("A warm bridge reread the source.");
            }
            else if (bytes <= 0 || observer.Validate(all, expected, files.Values) < expected.Sum(t => t.Length))
                throw new InvalidDataException("A different bridge was reused.");
        }
    }

    private static void RejectVisualFrame(DirectoryInfo path, PipelineJob job, PipelineStage[] stages,
        Dictionary<string, System.Text.Json.JsonElement> labels, CancellationToken ct)
    {
        var target = path.CreateSubdirectory("malformed");
        string model = Path.Combine(path.FullName, "weights-stage-1");
        var data = File.ReadAllBytes(Path.Combine(path.FullName, "stage-1-0", "input.activation"));
        // Header, tensor count, scalar type, rank, first dimension.
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(21), int.MaxValue);
        File.WriteAllBytes(Path.Combine(target.FullName, "input.activation"), data);
        try
        {
            PipelineRunner.RunModel(target.FullName, model, new(job, labels, new(stages, 1)), job.Limits!, 1, ct);
        }
        catch (InvalidDataException) { return; }
        throw new InvalidDataException("An oversized visual activation was accepted.");
    }
}
