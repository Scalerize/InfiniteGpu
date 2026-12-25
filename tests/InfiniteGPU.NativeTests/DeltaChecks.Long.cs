using System.Diagnostics;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;
using static TorchSharp.torch;

internal static partial class DeltaChecks
{
    internal static async Task LongAsync(string path, int length, int chunk, CancellationToken ct)
    {
        set_num_threads(1);
        var source = new SafeTensorArchive(path);
        var config = DecoderConfig.Read(path, archive: source);
        var shape = config.Shape;
        if (shape.Delta is null || length < 1 || length >= shape.Context || chunk < 1 || chunk > length)
            throw new InvalidDataException("Expected a recurrent model with enough context for the prompt and decode.");
        var prompt = new int[length];
        var random = new Random(710);
        for (int i = 0; i < length; ++i) prompt[i] = random.Next(shape.Vocabulary);
        var job = new Workload(length + 1, chunk, Frames: 2, InferenceOnly: true,
            ReturnToEmbedding: shape.Tied, SourceWeightBytes: config.SourceWeightBytes);
        WorkerOffer[] offers = [new("a", 768L << 20, 12e9, 60e6, .001, false),
            new("b", 768L << 20, 9.5e9, 40e6, .001, false)];
        var options = new PlacementOptions(EstimatedInputTokens: length);
        long baseline = Tensor.TotalCount;
        var reference = await Predict(job, 1);
        var actual = await Predict(job with { ChunkTokens = Math.Max(1, chunk - 1), StreamWeights = true }, 2);
        double error = actual.Zip(reference).Max(pair => pair.First.Id == pair.Second.Id ?
            Math.Abs(pair.First.Score - pair.Second.Score) : double.PositiveInfinity);
        if (actual.Count != reference.Count || !(error <= 1e-4))
            throw new InvalidDataException($"Changed long-context prediction {error:E3}.");
        if (Tensor.TotalCount != baseline) throw new InvalidDataException($"Leaked {Tensor.TotalCount - baseline} tensors.");
        Console.WriteLine($"PASS {length} input tokens, tiled and resident Δscore {error:E3}.");

        async Task<List<PredictedToken>> Predict(Workload workload, int count)
        {
            var placement = PipelinePlanner.Plan(shape, workload, offers, count, options);
            var stages = new List<IDecoderStage>();
            var watch = Stopwatch.StartNew();
            try
            {
                foreach (var stage in placement.Stages)
                    stages.Add(new DecoderStage(new(config, workload, stage.Layers), source, stage.PeakBytes, ct: ct));
                await using var pipeline = new DecoderPipeline(stages);
                stages.Clear();
                double setup = watch.Elapsed.TotalMilliseconds;
                watch.Restart();
                var result = new List<PredictedToken>();
                await foreach (var token in pipeline.GenerateAsync(prompt, 2, ct)) result.Add(token);
                var elapsed = watch.Elapsed.TotalSeconds;
                Console.WriteLine($"{length} positions, {count} stages, chunk={workload.ChunkTokens}, " +
                    $"layers={string.Join('+', placement.Stages.Select(p => p.Layers.Count))}, " +
                    $"reserved={string.Join('/', placement.Stages.Select(p => p.PeakBytes >> 20))}MiB, " +
                    $"process peak={Process.GetCurrentProcess().PeakPagedMemorySize64 >> 20}MiB, " +
                    $"setup={setup:F1}ms forward={elapsed:F3}s tokens={string.Join(',', result.Select(t => t.Id))}.");
                return result;
            }
            finally
            {
                foreach (var stage in stages) await stage.DisposeAsync();
            }
        }
    }
}
