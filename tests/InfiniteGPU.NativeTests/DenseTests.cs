using System.Diagnostics;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;
using static TorchSharp.torch;

internal static class DenseTests
{
    internal static async Task CheckAsync(string directory, string prompt, int stageCount, int limit, int threads, bool stream = false, bool sameChunk = false)
    {
        set_num_threads(threads);
        await WithModelAsync(directory, (config, weights, tokenizer) =>
            VerifyAsync(config, weights, tokenizer, prompt, stageCount, limit, stream, sameChunk));
    }

    internal static async Task WithModelAsync(string directory, Func<DecoderConfig, IWeights, DecoderTokenizer, Task> run)
    {
        if (File.Exists(directory))
        {
            var archive = await GgufArchive.OpenAsync(directory, 32 << 20, CancellationToken.None);
            var local = Directory.CreateTempSubdirectory("igpu-gguf-");
            try
            {
                await File.WriteAllBytesAsync(Path.Combine(local.FullName, "tokenizer.json"),
                    GgufVocabulary.Build(archive.Metadata, 64 << 20, CancellationToken.None));
                using var tokenizer = new DecoderTokenizer(local.FullName);
                await run(archive.Config, archive, tokenizer);
            }
            finally { local.Delete(true); }
            return;
        }
        using var native = new DecoderTokenizer(directory);
        var weights = new SafeTensorArchive(directory);
        await run(DecoderConfig.Read(directory, archive: weights), weights, native);
    }

    private static async Task VerifyAsync(DecoderConfig config, IWeights weights, DecoderTokenizer tokenizer, string prompt, int stageCount,
        int limit, bool stream, bool sameChunk)
    {
        int[] tokens = tokenizer.Encode(prompt);
        Console.WriteLine($"Prompt {string.Join(',', tokens)}");
        var reference = new Workload(checked(tokens.Length + limit - 1), tokens.Length,
            SourceWeightBytes: config.SourceWeightBytes, InferenceOnly: true);
        long resident = PipelinePlanner.EstimateBytes(config.Shape, reference, new(0, config.NumHiddenLayers));
        long available = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        bool streamReference = stream && (resident > available / 8 ||
            Environment.GetEnvironmentVariable("INFINITEGPU_STREAM_REFERENCE") == "1");
        var full = await RunAsync(1, streamReference, tokens.Length);
        var split = await RunAsync(stageCount, stream, sameChunk ? tokens.Length : Math.Max(1, tokens.Length / 2));
        Console.WriteLine($"Greedy {string.Join(',', full.Select(p => $"{p.Id}/{p.Score:F5}"))}");
        if (!full.Select(p => p.Id).SequenceEqual(split.Select(p => p.Id)))
            throw new InvalidDataException("Greedy decoding changed across the layer partition.");
        var error = full.Zip(split).Max(pair => Math.Abs(pair.First.Score - pair.Second.Score));
        if (!float.IsFinite(error) || error > 0.001) throw new InvalidDataException($"Different token scores, maximum error {error:G8}. Split: {string.Join(',', split.Select(p => p.Score))}.");
        Console.WriteLine($"PASS {config.ModelType} {split.Count} generated ids, maximum score error {error}, text: " +
            tokenizer.Decode(split.Select(p => p.Id)));

        Task<List<PredictedToken>> RunAsync(int count, bool streamed, int chunk) =>
            GenerateAsync(config, weights, tokens, limit, count, streamed, chunk);
    }

    internal readonly record struct Performance(double LoadMs, double PrefillMs, double DecodeMs, long ReservedBytes)
    {
        internal double TotalMs => LoadMs + PrefillMs + DecodeMs;
    }

    internal static async Task<List<PredictedToken>> GenerateAsync(DecoderConfig config, IWeights weights,
        int[] tokens, int limit, int count, bool streamed, int chunk, Workload? workload = null,
        Action<Performance>? report = null, Func<StageDefinition, IWeights, long, IDecoderStage>? create = null)
    {
        var job = workload ?? new Workload(checked(tokens.Length + limit - 1), chunk,
            ReturnToEmbedding: count > 1 && config.TieWordEmbeddings,
            SourceWeightBytes: config.SourceWeightBytes, InferenceOnly: true) { StreamWeights = streamed };
        var stages = new List<IDecoderStage>();
        long reserved = 0;
        var load = Stopwatch.StartNew();
        for (int i = 0; i < count; ++i)
        {
            int first = i * config.NumHiddenLayers / count;
            int end = (i + 1) * config.NumHiddenLayers / count;
            var definition = new StageDefinition(config, job, new(first, end - first));
            reserved += definition.PeakBytes;
            var subset = new AssignedWeights(weights, WeightLayout.ForStage(config.Shape, definition.Layers,
                job.ReturnToEmbedding).Select(w => w.Name).ToHashSet(StringComparer.Ordinal));
            stages.Add(create?.Invoke(definition, subset, definition.PeakBytes) ??
                new DecoderStage(definition, subset, definition.PeakBytes));
        }
        await using var pipeline = new DecoderPipeline(stages);
        load.Stop();
        var timer = Stopwatch.StartNew();
        var result = new List<PredictedToken>();
        double prefill = 0;
        await foreach (var token in pipeline.GenerateAsync(tokens, limit))
        {
            if (result.Count == 0) prefill = timer.Elapsed.TotalMilliseconds;
            result.Add(token);
        }
        if (report != null)
        {
            report(new(load.Elapsed.TotalMilliseconds, prefill, timer.Elapsed.TotalMilliseconds - prefill, reserved));
            return result;
        }
        Console.WriteLine($"{count} stages (streamed={streamed} chunk={chunk}) load {load.Elapsed.TotalSeconds:F2}s, generate {timer.Elapsed.TotalSeconds:F2}s, " +
            $"peak {Process.GetCurrentProcess().PeakWorkingSet64 >> 20}MiB.");
        return result;
    }

    private sealed class AssignedWeights(IWeights archive, HashSet<string> allowed) : IWeights
    {
        public WeightSlice Resolve(string name) => allowed.Contains(name) ? archive.Resolve(name) :
            throw new InvalidDataException("Access outside assigned layers.");
    }
}
