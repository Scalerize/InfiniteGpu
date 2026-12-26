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
    internal static async Task RunAsync(string[] args)
    {
        set_num_threads(1);
        var baseline = Tensor.TotalCount;
        if (args.Length > 1 || args.Length == 1 && Directory.Exists(args[0]))
            throw new ArgumentException("Expected an optional fresh export directory.");
        var root = args.Length == 1 ? Directory.CreateDirectory(args[0]) : Directory.CreateTempSubdirectory("InfiniteGPU-Media-");
        try
        {
            foreach (string kind in new[] { "plain", "packed", "gated", "bf16" })
            {
                var model = root.CreateSubdirectory(kind);
                if (kind == "gated")
                {
                    MixedPrecisionChecks.WriteModel(model, true);
                    File.WriteAllText(Path.Combine(model.FullName, "processor_config.json"), """
                        {"image_processor":{"patch_size":2,"temporal_patch_size":2,"merge_size":2,"max_image_tokens":12}}
                        """);
                    File.WriteAllText(Path.Combine(model.FullName, "video_preprocessor_config.json"), """
                        {"patch_size":2,"temporal_patch_size":2,"merge_size":2,"max_video_frame_tokens":9,"num_frames":6}
                        """);
                }
                else HybridPipelineFixture.Write(model.FullName, kind == "packed", kind == "bf16");
                await CheckAsync(model, kind, args.Length > 0);
                if (kind == "plain") await CheckMarkersAsync(model.FullName);
            }
            if (args.Length > 0) await CodebookClusterChecks.ExportAsync(root);
        }
        finally { if (args.Length == 0) root.Delete(true); }
        if (Tensor.TotalCount != baseline) throw new InvalidDataException($"Leaked {Tensor.TotalCount - baseline} tensors.");
    }

    private static async Task<BatchToken[]> CheckAsync(DirectoryInfo model, string kind, bool save)
    {
        string directory = model.FullName;
        using var hub = new HubClient(new RepositoryFixture(directory));
        var revision = await hub.ResolveAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, default);
        var config = revision.Config;
        var rows = await PrepareAsync(model, hub, kind is "gated" or "grid");
        if (!save && kind is "gated" or "grid")
        {
            // A text row after the last media file must not reuse its coordinates or embeddings.
            using var plain = new DecoderTokenizer(directory, bos: config.Gated?.BosTokenId);
            var prompt = rows[0].Prompt with { Text = "v5 v7", Files = [] };
            var text = plain.Encode(prompt.Text);
            if (config.Gated != null)
            {
                using var local = new CheckpointTokenizer(directory, directory);
                var expected = MediaPromptTokens.Encode(local, prompt.Layout, prompt.Text, config.VocabSize, []);
                if (!expected.SequenceEqual(text)) throw new InvalidDataException("Local and cooperative BOS differ.");
            }
            rows = [.. rows, new(prompt, [], text, null)];
        }
        var archive = new SafeTensorArchive(directory);
        int context = rows.Max(row => row.Ids.Length) + Count;
        var dense = new Workload(context, context, InferenceOnly: true);
        var prompts = rows.Select(r => r.Prompt).ToArray();
        var reference = await DenseAsync(model, archive, new(config, dense, new(0, config.NumHiddenLayers)), rows);
        var media = dense with { LeaderMediaFileBytes = prompts.SelectMany(x => x.Files).Sum(f => f.Bytes) };
        int layers = config.NumHiddenLayers;
        LayerRange[] split = [new(0, 2), new(2, layers - 2)];
        double maximum = await Run([new(0, layers)], media, reference);
        var streamed = media with { ChunkTokens = 3, StreamWeights = true, ReturnToEmbedding = config.Shape.Tied };
        if (kind == "plain") CheckInputs(model, new(config, streamed, split[0]), rows);
        maximum = Math.Max(maximum, await Run(split, streamed, reference));
        maximum = Math.Max(maximum, await Run([new(0, 1), new(1, 2), new(3, layers - 3)], media with { ChunkTokens = 1 }, reference));
        if (kind == "bf16")
        {
            if (config.Dtype != "bfloat16") throw new InvalidDataException("Missed homogeneous BF16 storage.");
            var reduced = dense with { ChunkTokens = streamed.ChunkTokens, WeightBytes = 2 };
            var bf16 = await DenseAsync(model, archive, new(config, reduced, new(0, config.NumHiddenLayers)), rows);
            streamed = streamed with { WeightBytes = 2 };
            double error = await Run(split, streamed, bf16);
            reference = bf16;
            Console.WriteLine($"PASS {kind} bfloat16 prefill, KV cache, projected rows and decode, max error {error:E3}");
        }
        if (save)
        {
            var job = new ClusterJob(Guid.NewGuid(), revision, streamed, split, Count, 0, 0, 1, 4 << 20,
                SequenceCount: rows.Length, JsonLines: rows.Length > 1);
            var assignment = new WorkerAssignment(job, 0, Guid.NewGuid(), null, 120, 120, 30);
            var witness = new { Assignment = assignment, Prompts = prompts, Ids = rows.Select(x => x.Ids), Expected = reference };
            File.WriteAllBytes(Path.Combine(directory, "media.json"), JsonSerializer.SerializeToUtf8Bytes(witness));
        }
        Console.WriteLine($"PASS {kind} {rows.Length} inputs, {reference.Length} tokens, {media.LeaderMediaFileBytes} bytes, " +
            $"1/2/3 stages, full/3/1-token chunks, max error {maximum:E3}");

        return reference;

        async Task<double> Run(LayerRange[] ranges, Workload work, BatchToken[] expectedBatch)
        {
            var leader = new StageDefinition(config, work, ranges[0]);
            var descriptors = prompts.Select(x => MediaInput.Describe(leader, x)).ToArray();
            using var tokenizer = new ProjectedPromptTokenizer(directory, leader, descriptors);
            var stages = new List<IDecoderStage>();
            var paths = new List<DirectoryInfo>();
            try
            {
                foreach (var range in ranges)
                {
                    var path = model.CreateSubdirectory($"split-{range.Start}");
                    paths.Add(path);
                    var definition = new StageDefinition(config, work, range);
                    var manifest = await hub.ReadManifestAsync(revision, definition, default);
                    await SafeTensorArchive.StageAsync(archive, definition, path.FullName, default);
                    var weights = new SafeTensorArchive(path.FullName);
                    if (manifest.Weights.Sum(t => t.Slice.Length) != weights.Tensors.Sum(t => t.Length) ||
                        weights.Tensors.Any(t => t.Name.Contains("vision_") || t.Name.Contains("audio_")))
                        throw new InvalidDataException("A text worker received unexpected encoder weights.");
                    var stage = new DecoderStage(definition, weights, definition.PeakBytes);
                    stages.Add(stage);
                    if (definition.First) tokenizer.Attach(stage);
                }
                var ids = rows.Select(r => tokenizer.Encode(r.Prompt.Text)).ToArray();
                if (rows.Where((r, i) => !r.Ids.SequenceEqual(ids[i])).Any())
                    throw new InvalidDataException("Tokenizer output changed.");
                await using var pipeline = new DecoderPipeline(stages);
                stages.Clear();
                int index = 0;
                double error = 0;
                await foreach (var item in pipeline.GenerateBatchAsync(ids, Count))
                    error = Math.Max(error, Difference(expectedBatch[index++], item));
                if (index != expectedBatch.Length || !(error <= 1e-4)) throw new InvalidDataException($"Incorrect scores ({error}).");
                return error;
            }
            finally
            {
                foreach (var stage in stages) await stage.DisposeAsync();
                foreach (var path in paths) path.Delete(true);
            }
        }
    }

    private static async Task<BatchToken[]> DenseAsync(DirectoryInfo model, SafeTensorArchive archive,
        StageDefinition full, Row[] rows)
    {
        await using var stage = new DecoderStage(full, archive, full.PeakBytes);
        var results = new List<BatchToken>();
        using var tokenizer = new CheckpointTokenizer(model.FullName, model.FullName);
        for (int i = 0; i < rows.Length; i++)
        {
            var row = rows[i];
            var session = Guid.NewGuid();
            var ids = new List<long>();
            DecoderReply reply;
            using (NewDisposeScope())
            {
                var features = row.Values.Length == 0 ? null : tensor(row.Values).view(-1, row.Prompt.Layout.Width);
                reply = stage.PrefillPrompt(session, row.Ids, features is null ? -1 : row.Prompt.Layout.Token,
                    features, default, row.Coordinates);
            }
            for (int n = 0; n < Count; n++)
            {
                bool end = full.Config.IsEnd(reply.TokenId);
                bool final = end || n + 1 == Count;
                results.Add(new(i, n, new(reply.TokenId, reply.Score), final));
                if (!end) ids.Add(reply.TokenId);
                if (final) break;
                reply = await stage.RunAsync(new(DecoderOp.Decode, session, row.Ids.Length + n, Tokens: [reply.TokenId]), default);
            }
            await stage.RunAsync(new(DecoderOp.Release, session), default);
            if (full.Workload.WeightBytes == 4 && row.Local != null && tokenizer.Decode(ids).Trim() != row.Local.Text)
                throw new InvalidDataException($"Local pipeline and dense decoder disagree on {row.Prompt.Layout.Kind}.");
        }
        return results.ToArray();
    }
}
