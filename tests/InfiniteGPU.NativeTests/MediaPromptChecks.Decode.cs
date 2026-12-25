using System.Diagnostics;
using System.Text.Json;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Pipelines.Text;
using static TorchSharp.torch;

internal static partial class MediaPromptChecks
{
    /// <summary>Test full-size checkpoints without building an additional local copy per worker.</summary>
    internal static async Task DecodeAsync(string[] args)
    {
        if (args is not [var source, var task, var input, var length, var chunk, var capacities, .. var options])
            throw new ArgumentException("Expected model, task, IGPA, output length, chunk size, worker MiB, [--capture folder] and optional text.");
        string? capture = null;
        if (options is ["--capture", var target, .. var remaining])
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(target);
            if (Directory.Exists(target) || File.Exists(target)) throw new ArgumentException("Expected a fresh witness directory.");
            capture = target;
            options = remaining;
        }
        set_num_threads(1);
        int tokens = int.Parse(length);
        var offers = LocalOffers(capacities);
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-Decode-");
        try
        {
            using var hub = new HubClient(new RepositoryFixture(source));
            var catalog = await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, default);
            var revision = catalog.Decoder ?? throw new InvalidDataException("A paired decoder is required.");
            var config = revision.Config;
            var network = catalog.ForTask(task, tokens).Network!;
            var archive = new SafeTensorArchive(source);
            var parts = ProjectionFiles(input);
            var layout = network.GridPrompt is { } grid ? MediaLayout.ForGrid(grid, task == "video-text-to-text", catalog.Markers)
                : network.Hybrid is { } path ? MediaLayout.ForHybrid(path, catalog.Markers)
                : ProjectionLayout(network.Gated!, VideoFrames(task), parts[0]);
            var root = temp.FullName;
            await File.WriteAllBytesAsync(Path.Combine(root, "tokenizer.json"), await hub.TokenizerAsync(revision, default));
            var files = StageMedia(root, parts);
            var prompt = MediaPrompt.Create(layout, options.SingleOrDefault(), files);
            var lookup = new Workload(layout.Positions, 1, InferenceOnly: true)
                { LeaderMediaFileBytes = files.Sum(f => f.Bytes) };
            var first = new StageDefinition(config, lookup, new(0, 1));
            var inputInfo = MediaInput.Describe(first, prompt);
            int[] ids;
            using (var tokenizer = new ProjectedPromptTokenizer(root, first, [inputInfo]))
                ids = tokenizer.Encode(prompt.Text);
            var work = new Workload(checked(ids.Length + tokens - 1), Math.Min(int.Parse(chunk), ids.Length),
                InferenceOnly: true, WeightBytes: config.Dtype == "bfloat16" ? 2 : 4, Frames: tokens,
                ReturnToEmbedding: config.Shape.Tied, SourceWeightBytes: config.SourceWeightBytes)
                { StreamWeights = true, LeaderMediaFileBytes = inputInfo.Bytes }.WithTokenizer(revision.VocabularyBytes, 16);
            var plan = PipelinePlanner.Plan(config.Shape, work, offers, offers.Length);
            var split = plan.Stages.Select(p => p.Layers).ToArray();
            Console.WriteLine($"{ids.Length} input tokens, {work.ChunkTokens} per chunk, {inputInfo.Bytes} IGPA bytes, " +
                $"{8 * work.WeightBytes}-bit compute, {split.Length} simulated worker budgets.");
            var reference = await ForwardAsync([new(0, config.NumHiddenLayers)]);
            var result = await ForwardAsync(split);
            if (reference.Length != result.Length || !result[^1].Final)
                throw new InvalidDataException("Incomplete media generation.");
            double error = 0;
            for (int i = 0; i < reference.Length; i++)
                error = Math.Max(error, Difference(reference[i], result[i]));
            if (!(error <= 1e-4)) throw new InvalidDataException($"Changed scores after layer cuts ({error}).");
            if (capture != null)
            {
                var cluster = new ClusterJob(Guid.NewGuid(), revision, work, split, tokens, 0, 0, 1, 4 << 20);
                var assignment = new WorkerAssignment(cluster, 0, Guid.NewGuid(), null, 120, 120, 30);
                var witness = new { Assignment = assignment, Prompts = new[] { prompt }, Ids = new[] { ids }, Expected = reference };
                Directory.CreateDirectory(capture);
                for (int i = 0; i < files.Length; i++)
                {
                    string name = MediaInput.FileName(0, i);
                    File.Copy(Path.Combine(root, name), Path.Combine(capture, name));
                }
                await File.WriteAllBytesAsync(Path.Combine(capture, "media.json"), JsonSerializer.SerializeToUtf8Bytes(witness));
            }
            Console.WriteLine($"PASS {config.NumHiddenLayers} layers, {result.Length} matching tokens, max error {error:E3}");

            async Task<BatchToken[]> ForwardAsync(LayerRange[] ranges)
            {
                var leader = new StageDefinition(config, work, ranges[0]);
                using var tokenizer = new ProjectedPromptTokenizer(root, leader, [inputInfo]);
                if (!ids.SequenceEqual(tokenizer.Encode(prompt.Text))) throw new InvalidDataException("Changed prompt.");
                var stages = new List<IDecoderStage>();
                var used = new HashSet<string>();
                try
                {
                    foreach (var range in ranges)
                    {
                        var definition = leader with { Layers = range };
                        var slices = await LocalWeightsAsync(hub, revision, archive, definition, used, default);
                        var stage = new DecoderStage(definition, new Union(slices), definition.PeakBytes);
                        stages.Add(stage);
                        if (definition.First) tokenizer.Attach(stage);
                    }
                    await using var pipeline = new DecoderPipeline(stages);
                    stages.Clear();
                    var output = new List<BatchToken>();
                    var timer = Stopwatch.StartNew();
                    await foreach (var item in pipeline.GenerateBatchAsync([ids], tokens))
                    {
                        output.Add(item);
                        Console.WriteLine($"  t={timer.Elapsed.TotalSeconds:F3}s output {output.Count}, score {item.Token.Score:G7}");
                    }
                    timer.Stop();
                    using var process = Process.GetCurrentProcess();
                    string text = tokenizer.Decode(output.Select(t => t.Token.Id).Where(id => !config.IsEnd(id)));
                    Console.WriteLine($"{ranges.Length} stages, {timer.Elapsed.TotalSeconds:F3}s, " +
                        $"process peak {process.PeakWorkingSet64 >> 20} MiB, decoded '{text}'");
                    return output.ToArray();
                }
                finally { foreach (var stage in stages) await stage.DisposeAsync(); }
            }
        }
        finally { temp.Delete(true); }
    }

    private static WorkerOffer[] LocalOffers(string capacities)
    {
        var offers = capacities.Split(',').Select((size, i) =>
            new WorkerOffer($"local-{i}", checked(long.Parse(size) * (1L << 20)), 12e9, 15e6, .020)).ToArray();
        return offers.Length >= 2 ? offers : throw new ArgumentException("Specify at least two workers.");
    }

    private static async Task<Dictionary<string, WeightSlice>> LocalWeightsAsync(HubClient hub, HubRevision revision,
        SafeTensorArchive archive, StageDefinition definition, HashSet<string> used, CancellationToken ct)
    {
        var manifest = await hub.ReadManifestAsync(revision, definition, ct);
        var slices = manifest.Weights.Select(t => archive.Resolve(t.Slice.Name)).ToDictionary(t => t.Name);
        var sharedTable = definition.Config.CrossAttention?.SharedTable;
        if (slices.Keys.Any(key => key != sharedTable && !used.Add(key))) throw new InvalidDataException("Duplicate layer weights.");
        var range = definition.Layers;
        Console.WriteLine($"  [{range.Start},{range.End}) {slices.Count} tensors, " +
            $"{slices.Values.Sum(s => s.Length)} B assigned, {definition.PeakBytes >> 20} MiB reserved");
        return slices;
    }

    private static double Difference(BatchToken expected, BatchToken actual)
    {
        if (expected.Sequence != actual.Sequence || expected.Position != actual.Position ||
            expected.Final != actual.Final || expected.Token.Id != actual.Token.Id)
            throw new InvalidDataException("Changed token or row order after partitioning.");
        return Math.Abs(actual.Token.Score - expected.Token.Score);
    }
}
