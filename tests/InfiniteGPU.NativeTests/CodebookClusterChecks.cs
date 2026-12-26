using System.Text.Json;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Pipelines.Text;

internal static class CodebookClusterChecks
{
    internal static async Task VerifyAsync(HubClient hub, DirectoryInfo source, PipelineBundle bundle,
        int frames, string text, byte[] reference, CancellationToken ct)
    {
        var revision = bundle.ForCatalog().CodebookDecoder ?? throw new InvalidDataException("Missing feedback revision.");
        var config = revision.Config;
        var shape = config.Shape;
        var head = config.Hybrid!.Feedback!;
        var archive = new SafeTensorArchive(source.FullName);
        if (reference.Length != CodebookReceipt.Size(frames, head.Codes.Codebooks))
            throw new InvalidDataException("Wrong codebook matrix size.");
        var root = source.CreateSubdirectory("cluster");
        using var cache = new TensorCache(root.CreateSubdirectory("cache").FullName, 1 << 20);
        var work = new Workload(32, 2, Frames: frames, ReturnToEmbedding: shape.Tied);
        var whole = new LayerRange(0, config.NumHiddenLayers);
        var plain = bundle.Decoder!;
        var ordinary = await cache.ManifestAsync(hub, plain, new(plain.Config, work, whole), ct);
        if (ordinary.Weights.Any(t => t.Slice.Name.Contains("depth_decoder.")))
            throw new InvalidDataException("The text-only path loaded the predictor.");

        await Run([whole], work, 1);
        await Run([new(0, 2), new(2, 2)], work with { StreamWeights = true }, 2);
        await Run([new(0, 1), new(1, 2), new(3, 1)], work with { ChunkTokens = 1 }, 2);
        await Run([
            whole with { Slice = new(0, 2, 0, 2, 0, 1, 0, 16) },
            whole with { Slice = new(1, 2, 2, 2, 1, 1, 16, 16) }
        ], work, 2);
        await Run([
            whole with { Slice = new(0, 3, 0, 2, 0, 1, 0, 12) },
            whole with { Slice = new(1, 3, 2, 2, 1, 1, 12, 12) },
            whole with { Slice = new(2, 3, 4, 0, 2, 0, 24, 8) }
        ], work with { StreamWeights = true }, 2);
        Console.WriteLine($"PASS codebook feedback {frames} frames, 1/2/3 stages and 2/3 tensor ranks, " +
            "repeated prompts, private predictor, byte-exact matrix before the codec");

        async Task Run(LayerRange[] ranges, Workload job, int rows)
        {
            var stages = new List<IDecoderStage>();
            var names = new HashSet<string>();
            bool tensor = ranges[0].Slice != null;
            var path = root.CreateSubdirectory(tensor ? $"t{ranges.Length}" : $"p{ranges.Length}");
            CodebookFeedback? predictor = null;
            try
            {
                foreach (var range in ranges)
                {
                    var folder = path.CreateSubdirectory($"stage{range.Slice?.Index ?? range.Start}").FullName;
                    var stage = new StageDefinition(config, job, range);
                    var wire = JsonSerializer.SerializeToUtf8Bytes(stage);
                    var lease = JsonSerializer.Deserialize<StageDefinition>(wire)!;
                    if (lease.Config.Shape != shape) throw new InvalidDataException("Changed feedback lease.");
                    var manifest = await cache.ManifestAsync(hub, revision, lease, ct);
                    await SafeTensorArchive.StageAsync(archive, lease, folder, ct);
                    var weights = new SafeTensorArchive(folder);
                    long bytes = weights.Tensors.Sum(t => t.Length);
                    if (bytes != PipelinePlanner.StoredBytes(shape, job, range) ||
                        bytes != manifest.Weights.Sum(t => t.Slice.Length) ||
                        PipelinePlanner.DiskBytes(shape, job, range) != bytes + (stage.First ? reference.Length : 0))
                        throw new InvalidDataException("Invalid predictor budget or cached manifest.");
                    foreach (var s in weights.Tensors)
                        if (!names.Add(s.Name) && !tensor || s.Name.StartsWith("audio_tokenizer.", StringComparison.Ordinal) ||
                            !stage.First && (s.Name.Contains("depth_decoder.") || s.Name.Contains("codebook_embedding.")))
                            throw new InvalidDataException("Wrong feedback assignment.");
                    var decoder = new DecoderStage(lease, weights, lease.PeakBytes);
                    stages.Add(decoder);
                    if (lease.First)
                    {
                        File.Copy(Path.Combine(source.FullName, "tokenizer.json"), Path.Combine(folder, "tokenizer.json"));
                        predictor = new(decoder, folder);
                    }
                }
                if (!names.SetEquals(archive.Tensors.Select(t => t.Name)))
                    throw new InvalidDataException("Incomplete predictor stage.");
                var prompts = Enumerable.Range(0, rows).Select(_ => predictor!.Encode(text)).ToArray();
                await using var pipeline = new DecoderPipeline(stages);
                stages.Clear();
                int completed = 0;
                await foreach (var item in pipeline.GenerateBatchAsync(prompts, frames, ct))
                {
                    if (item.Sequence != completed) throw new InvalidDataException("Wrong frame sequence.");
                    if (!item.Final) continue;
                    var file = Path.Combine(path.FullName, "stage0", CodebookReceipt.FileName(completed));
                    var bytes = await File.ReadAllBytesAsync(file, ct);
                    if (!bytes.SequenceEqual(reference)) throw new InvalidDataException("Codebook feedback drift.");
                    File.Delete(file);
                    completed++;
                }
                if (completed != rows) throw new InvalidDataException("Missing codebook receipt.");
            }
            finally
            {
                foreach (var stage in stages) await stage.DisposeAsync();
                predictor?.Dispose();
            }
        }
    }

    internal static async Task ExportAsync(DirectoryInfo root)
    {
        var folder = root.CreateSubdirectory("voice");
        HybridSpeechFixture.Write(folder.FullName, false);
        using var hub = new HubClient(new RepositoryFixture(folder.FullName));
        var catalog = await hub.MeasureAsync(await hub.InspectAsync(RepositoryFixture.Repository,
            RepositoryFixture.Revision, default), new(), default);
        var model = catalog.CodebookDecoder!;
        var work = new Workload(32, 2, Frames: 5, ReturnToEmbedding: model.Config.Shape.Tied) { StreamWeights = true };
        var job = new ClusterJob(Guid.NewGuid(), model, work, [new(0, 2), new(2, 2)], 5, 0, 0, 1, 4 << 20,
            SequenceCount: 2, JsonLines: true);
        File.WriteAllBytes(Path.Combine(folder.FullName, "feedback.json"), JsonSerializer.SerializeToUtf8Bytes(job));
    }
}
