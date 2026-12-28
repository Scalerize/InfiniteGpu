using System.Diagnostics;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Transport;
using InfiniteGPU.Language.Transformer;

namespace InfiniteGPU.KernelTests;

/// <summary>Exercise the real text tower, including a split just before the per-layer
/// lookup. The archive is supplied by the caller and can have any repository name.</summary>
internal static class IndexedDecoding
{
    private static readonly int[] Prompt = [42, 13, 72, 17, 88, 102, 3, 111, 97, 32, 49, 22, 11, 205];

    internal static async Task RunAsync(string directory, CancellationToken ct)
    {
        var weights = new SafeTensorArchive(directory);
        var config = DecoderConfig.Read(directory, archive: weights);
        var model = config.Shape;
        if (model.Delta is not { Streams.Lexical: { } lexical, Index: not null } || model.Layers < 3)
            throw new InvalidDataException("This test needs residual streams, a lookup and an attention index.");
        var owned = new HashSet<string>(StringComparer.Ordinal);
        LayerRange[] parts = [new(0, 1), new(1, 1), new(2, model.Layers - 2)];
        foreach (var range in parts)
            foreach (var item in WeightLayout.ForStage(model, range, false))
            {
                if (!owned.Add(item.Name) || item.StorageType == "I64" && range.Start != 0)
                    throw new InvalidDataException("Incorrect partition ownership.");
                weights.Resolve(item.Name).Validate(item);
            }
        if (!owned.SetEquals(WeightLayout.ForStage(model, new(0, model.Layers), false).Select(t => t.Name)))
            throw new InvalidDataException("The split did not conserve the checkpoint.");
        Console.WriteLine($"layers={model.Layers} state={model.StateWidth} lexical={lexical.Rows} tensors={owned.Count} bytes={owned.Sum(n => weights.Resolve(n).Length)}");
        var job = new Workload(20, 16, 2, SourceWeightBytes: config.SourceWeightBytes);
        // Keep the checkpoint unchanged. Remove the family and replace explicit
        // indexed-attention labels with the ordinary attention labels used by some exports.
        var inferred = RebindByTensors(directory, weights);
        if (inferred.Delta?.Pattern != model.Delta.Pattern || inferred.Delta?.Index != model.Delta.Index)
            throw new InvalidDataException("A spelling difference disabled a learned attention index.");
        var expected = await Generate(job, [new(0, model.Layers)]);
        var rebound = await Generate(job, [new(0, model.Layers)], inferred);
        if (!expected.SequenceEqual(rebound)) throw new InvalidDataException("Inferred attention changed the predictions.");
        foreach (var mode in new[]
        {
            job, job with { ChunkTokens = 3, StreamWeights = true }, job with { ChunkTokens = 1 },
            job with { ChunkTokens = 5, AttentionPageTokens = 3, StreamWeights = true }
        })
        {
            var result = await Generate(mode, parts);
            for (int i = 0; i < result.Count; i++)
                if (expected[i].Id != result[i].Id || Math.Abs(expected[i].Score - result[i].Score) > 2e-4)
                    throw new InvalidDataException($"Partition changed token {i}: {expected[i]} versus {result[i]}.");
        }
        // A full final group followed by a partial tail must reuse the whole
        // compressed history, even if the last group exactly filled its allocation.
        if (model.Delta.Index.RequiresSelection(16))
        {
            int[] prompt = [.. Prompt[..^1], 206, 13392, 84388];
            var tail = job with { ContextTokens = 19, ChunkTokens = 16 };
            var mono = await Generate(tail, [new(0, model.Layers)], prompt: prompt);
            var divided = await Generate(tail with { ChunkTokens = 3, AttentionPageTokens = 5 }, parts, inferred, prompt);
            for (int i = 0; i < mono.Count; ++i)
                if (mono[i].Id != divided[i].Id || Math.Abs(mono[i].Score - divided[i].Score) > 2e-4)
                    throw new InvalidDataException("The last incomplete key group lost its history.");
            await Generate(job, parts, inferred, [.. Prompt[..^1], 206]);
        }
        var training = job with { AdapterRank = 2, ContextTokens = 24, ChunkTokens = 24 };
        var baseline = await Train(training, [new(0, model.Layers)]);
        var replay = await Train(training with { CheckpointActivations = true, StreamWeights = true }, parts);
        if (Math.Abs(baseline.Loss - replay.Loss) > 2e-5 ||
            Math.Abs(baseline.GradientNorm - replay.GradientNorm) > 2e-4 * (1 + baseline.GradientNorm))
            throw new InvalidDataException("Partition changed the LoRA update.");

        DecoderPipeline Open(Workload workload, LayerRange[] stages, DecoderConfig? variant = null) =>
            new(stages.Select(range => new WireStage(new DecoderStage(new(variant ?? config, workload, range), weights, 512L << 20, ct: ct))));

        async Task<List<PredictedToken>> Generate(Workload workload, LayerRange[] stages,
            DecoderConfig? variant = null, int[]? prompt = null)
        {
            await using var pipeline = Open(workload, stages, variant);
            var results = new List<PredictedToken>();
            var watch = Stopwatch.StartNew();
            await foreach (var prediction in pipeline.GenerateAsync(prompt ?? Prompt, 3, ct)) results.Add(prediction);
            Console.WriteLine(FormattableString.Invariant($"stages={stages.Length} chunk={workload.ChunkTokens} page={workload.AttentionPageTokens} streamed={workload.StreamWeights} time={watch.Elapsed.TotalMilliseconds:F2}ms {string.Join(' ', results)}"));
            if (results.Count != 3 || results.Any(t => !float.IsFinite(t.Score))) throw new InvalidDataException("Incomplete prediction.");
            return results;
        }

        async Task<StepReport> Train(Workload workload, LayerRange[] stages)
        {
            await using var pipeline = Open(workload, stages);
            int[][] sequences = [Prompt, Prompt[..7]];
            var result = await pipeline.TrainBatchAsync(sequences, 0.0001, 1, ct);
            if (!double.IsFinite(result.Loss) || !(result.GradientNorm > 0) ||
                result.Examples != sequences.Sum(row => row.Length - 1))
                throw new InvalidDataException("Missing training results.");
            Console.WriteLine($"stages={stages.Length} {result}");
            return result;
        }
    }

    private static DecoderConfig RebindByTensors(string directory, SafeTensorArchive weights)
    {
        var root = JsonNode.Parse(File.ReadAllBytes(Path.Combine(directory, "config.json")))!.AsObject();
        var text = (root["text_config"] ?? root).AsObject();
        foreach (var section in new[] { root, text })
        {
            section.Remove("architectures");
            section.Remove("model_type");
        }
        if (text["layer_types"] is JsonArray layers)
            for (int i = 0; i < layers.Count; i++)
                if (layers[i]?.GetValue<string>() == "indexed_attention") layers[i] = "full_attention";
        var temporary = Directory.CreateTempSubdirectory("decoder-layout-");
        try
        {
            File.WriteAllText(Path.Combine(temporary.FullName, "config.json"), root.ToJsonString());
            return DecoderConfig.Read(temporary.FullName, archive: weights);
        }
        finally { temporary.Delete(recursive: true); }
    }

    internal sealed class WireStage(DecoderStage stage) : IDecoderStage
    {
        public StageDefinition Definition => stage.Definition;
        public DecoderTrainingProfile TrainingProfile => stage.TrainingProfile;
        public ValueTask DisposeAsync() => stage.DisposeAsync();

        public async ValueTask<DecoderReply> RunAsync(DecoderRequest request, CancellationToken ct)
        {
            if (!Definition.First && request.Op is DecoderOp.Decode or DecoderOp.Forward && request.Tokens != null)
                throw new InvalidDataException("Raw tokens leaked to a remote layer.");
            var incoming = DecoderCodec.ReadRequest(DecoderCodec.Encode(request, true));
            if (!Definition.First) DecoderPayload.ValidateFollower(Definition, incoming);
            var response = await stage.RunAsync(incoming, ct);
            return DecoderCodec.ReadReply(DecoderCodec.Encode(response, compact: true));
        }
    }
}
