using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;
using static TorchSharp.torch;

namespace InfiniteGPU.KernelTests;

internal static partial class ExpertChecks
{
    internal static async Task RunAsync(string directory, CancellationToken ct)
    {
        if (File.Exists(directory))
        {
            var file = await GgufArchive.OpenAsync(directory, 64 << 20, ct);
            var experts = file.Config.Experts ?? throw new InvalidDataException("A sparse GGUF decoder is required.");
            double error = CompareAllExperts(file.Config, file, experts.Pattern.IndexOf('e'), ct);
            Console.WriteLine(JsonSerializer.Serialize(new { experts, error }));
            var dense = await RunAsync(file.Config, file, 1, false, ct);
            Compare(dense, await RunAsync(file.Config, file, Math.Min(2, file.Config.NumHiddenLayers), true, ct));
            return;
        }
        var archive = new SafeTensorArchive(directory);
        var config = DecoderConfig.Read(directory, archive: archive);
        var geometry = config.Experts ?? throw new InvalidDataException("A sparse decoder is required.");
        int layer = geometry.Pattern.IndexOf('e');
        double reference = CompareAllExperts(config, archive, layer, ct);
        Console.WriteLine(JsonSerializer.Serialize(new { geometry, reference }));
        var baseline = await RunAsync(config, archive, 1, false, ct);
        Compare(baseline, await RunAsync(config, archive, Math.Min(2, config.NumHiddenLayers), true, ct));
        if (geometry.Stacked) return;
        foreach (var packing in new[] { ExpertPacking.Stacked, ExpertPacking.FusedGateUp })
        {
            string path = Path.GetTempFileName();
            try
            {
                var (packed, weights) = Repack(config, directory, archive, path, packing);
                foreach (bool stream in new[] { false, true })
                    Compare(baseline, await RunAsync(packed, weights, Math.Min(2, config.NumHiddenLayers), stream, ct));
            }
            finally { File.Delete(path); }
        }
    }

    private sealed record Observation(PredictedToken[] Tokens, StepReport[] Steps, float[] Weights);

    private static async Task<Observation> RunAsync(DecoderConfig config, IWeights weights, int count,
        bool stream, CancellationToken ct)
    {
        int[] prompt = [1, 4, 9, 7, 3, 11, 5, 14];
        var job = new Workload(32, 16, AdapterRank: 4, ReturnToEmbedding: config.TieWordEmbeddings,
            SourceWeightBytes: config.SourceWeightBytes) { StreamWeights = stream };
        var stages = new DecoderStage[count];
        long assigned = 0;
        var clock = Stopwatch.StartNew();
        for (int i = 0; i < count; ++i)
        {
            int begin = i * config.NumHiddenLayers / count;
            var range = new LayerRange(begin, (i + 1) * config.NumHiddenLayers / count - begin);
            var definition = new StageDefinition(config, job, range);
            long bytes = WeightLayout.ForStage(config.Shape, range, job.ReturnToEmbedding).Sum(t => weights.Resolve(t.Name).Length);
            if (PipelinePlanner.StoredBytes(config.Shape, job, range) != bytes)
                throw new InvalidDataException("Inexact model stage size.");
            assigned += bytes;
            stages[i] = new DecoderStage(definition, weights, definition.PeakBytes, ct: ct);
        }
        await using var pipeline = new DecoderPipeline(stages);
        if (assigned != PipelinePlanner.ModelBytes(config.Shape, config.SourceWeightBytes))
            throw new InvalidDataException("A layer was duplicated or omitted.");
        double setupMs = clock.Elapsed.TotalMilliseconds;
        clock.Restart();
        var predictions = new List<PredictedToken>();
        await foreach (var item in pipeline.GenerateAsync(prompt, 4, ct)) predictions.Add(item);
        double inferenceMs = clock.Elapsed.TotalMilliseconds;
        clock.Restart();
        var reports = new StepReport[3];
        for (int i = 0; i < reports.Length; ++i)
        {
            reports[i] = await pipeline.TrainStepAsync(prompt, .003, 1, ct);
            if (reports[i].GradientNorm <= 0 || !double.IsFinite(reports[i].Loss + reports[i].GradientNorm))
                throw new ArithmeticException("Invalid sparse training step.");
        }
        var state = await pipeline.SnapshotAsync(ct);
        var values = new SortedDictionary<string, float[]>(StringComparer.Ordinal);
        foreach (var shard in state.Stages)
        {
            int length = checked((int)BinaryPrimitives.ReadInt64LittleEndian(shard));
            using var json = JsonDocument.Parse(shard.AsMemory(8, length));
            foreach (var item in json.RootElement.EnumerateObject())
            {
                if (item.Name == "__metadata__") continue;
                var range = item.Value.GetProperty("data_offsets");
                int first = range[0].GetInt32(), last = range[1].GetInt32();
                values.Add(item.Name, MemoryMarshal.Cast<byte, float>(shard.AsSpan(length + 8 + first, last - first)).ToArray());
            }
        }
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            packing = config.Experts!.Packing.ToString(), count, stream, assigned, setupMs, inferenceMs,
            trainingMs = clock.Elapsed.TotalMilliseconds, loss = reports[^1].Loss, tokens = predictions.Select(p => p.Id),
            peak = stages.Max(stage => stage.Definition.PeakBytes)
        }));
        return new(predictions.ToArray(), reports, values.Values.SelectMany(v => v).ToArray());
    }

    private static void Compare(Observation expected, Observation actual)
    {
        if (expected.Weights.Length != actual.Weights.Length ||
            !expected.Tokens.Select(t => t.Id).SequenceEqual(actual.Tokens.Select(t => t.Id)))
            throw new InvalidDataException("Split inference or adapter dimensions diverged.");
        double scores = actual.Tokens.Zip(expected.Tokens).Max(t => Math.Abs(t.First.Score - t.Second.Score));
        double loss = actual.Steps.Zip(expected.Steps).Max(s => Math.Abs(s.First.Loss - s.Second.Loss));
        double gradients = actual.Steps.Zip(expected.Steps).Max(s => Math.Abs(s.First.GradientNorm / s.Second.GradientNorm - 1));
        double weights = actual.Weights.Zip(expected.Weights).Max(t => Math.Abs(t.First - t.Second));
        Console.WriteLine(JsonSerializer.Serialize(new { scores, loss, gradients, weights }));
        if (!double.IsFinite(scores + loss + gradients + weights) || scores > 1e-4 || loss > 1e-4 ||
            gradients > 2e-4 || weights > 2e-5) throw new ArithmeticException("A sparse trajectory diverged.");
    }
}
