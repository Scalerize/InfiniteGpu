using System.Diagnostics;
using System.Text.Json;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;

namespace InfiniteGPU.KernelTests;

/// <summary>Exercise the shipping stage using an unchanged subset of SmolLM2, keeping process memory below one GiB.</summary>
internal static class StageBench
{
    private const int Layers = 2;
    private const int Budget = 1024 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task RunAsync(string mode, string directory, string output, CancellationToken ct)
    {
        var config = DecoderConfig.Read(directory);
        if (config.Shape is not { Heads: 9, KeyValueHeads: 3, HeadWidth: 64, Vocabulary: 49152, Layers: 30, Tied: true })
            throw new InvalidDataException("This benchmark requires the SmolLM2 135M weights.");
        var archive = new SafeTensorArchive(directory);
        var training = mode == "training";
        var layersOnly = mode == "decode";
        var stability = mode == "stability";
        if (!layersOnly && !training && !stability && mode != "generation") throw new ArgumentException("Unknown kernel test.");
        // The direct-stage run has no final head. The other cases add the original norm and tied projection.
        if (!layersOnly && !stability) config = config with { NumHiddenLayers = Layers, EosTokenId = null };
        int prefix = stability ? 257 : 2048;
        var job = training ? new Workload(384, 384, AdapterRank: 4) : new Workload(prefix + 64, 128);
        var definition = new StageDefinition(config, job, new LayerRange(0, Layers));
        Directory.CreateDirectory(output);
        string file = Path.Combine(output, mode + ".json");
        if (File.Exists(file)) throw new IOException("Report folder already contains a result.");
        var stage = new DecoderStage(definition, archive, Budget, ct: ct);
        if (layersOnly || stability)
        {
            await using var release = stage;
            await DecodeAsync(stage, prefix, stability, file, ct);
            return;
        }
        await using var pipeline = new DecoderPipeline([stage]);
        if (training) await TrainAsync(pipeline, output, file, ct);
        else await GenerateAsync(pipeline, prefix, file, ct);
    }

    private static int[] Sequence(int length, int offset = 0) =>
        Enumerable.Range(offset, length).Select(i => (i * 331 + i * i * 7 + 34) % 49152).ToArray();

    private static (long WorkingSet, long PrivateBytes) Memory()
    {
        using var process = Process.GetCurrentProcess();
        return (process.WorkingSet64, process.PrivateMemorySize64);
    }

    private static async Task DecodeAsync(DecoderStage stage, int prefix, bool stability, string file, CancellationToken ct)
    {
        int generated = stability ? 8 : 64;
        int runs = stability ? 32 : 5;
        var prompt = Sequence(prefix + generated);
        var reports = new List<object>();
        float[]? first = null, last = null;
        for (int repeat = -1; repeat < runs; repeat++)
        {
            var id = Guid.NewGuid();
            var allocated = GC.GetTotalAllocatedBytes();
            var timer = Stopwatch.StartNew();
            float[]? value = null;
            for (int at = 0; at < prefix; at += 128)
            {
                var chunk = prompt.AsSpan(at, Math.Min(prefix - at, 128)).ToArray();
                var result = await stage.RunAsync(new(DecoderOp.Decode, id, at, Tokens: chunk), ct);
                value = result.Activations!;
            }
            double prefill = timer.Elapsed.TotalMilliseconds;
            var hidden = (value ?? throw new InvalidDataException("Missing prefill result.")).AsSpan()[^576..].ToArray();
            timer.Restart();
            for (int at = prefix; at < prompt.Length; at++)
            {
                var result = await stage.RunAsync(new(DecoderOp.Decode, id, at, Tokens: [prompt[at]]), ct);
                value = result.Activations!;
            }
            double decode = timer.Elapsed.TotalMilliseconds;
            await stage.RunAsync(new(DecoderOp.Release, id), ct);
            if (first is not null && (!hidden.AsSpan().SequenceEqual(first) || !value.AsSpan().SequenceEqual(last)))
                throw new ArithmeticException("Repeated generation changed the hidden state.");
            first = hidden;
            last = value;
            if (repeat < 0) continue;
            var (working, resident) = Memory();
            var report = new { repeat, prefill, decode, working, resident, allocated = GC.GetTotalAllocatedBytes() - allocated };
            reports.Add(report);
            Console.WriteLine(JsonSerializer.Serialize(report, Json));
        }
        await SaveAsync(file, new { layers = Layers, prefix, generated, reports, first, last }, ct);
    }

    private static async Task GenerateAsync(DecoderPipeline pipeline, int prefix, string file, CancellationToken ct)
    {
        var prompt = Sequence(prefix);
        var reports = new List<object>();
        PredictedToken[]? reference = null;
        for (int repeat = -1; repeat < 5; repeat++)
        {
            var stream = new List<PredictedToken>();
            double prefill = 0;
            var timer = Stopwatch.StartNew();
            await foreach (var item in pipeline.GenerateAsync(prompt, 33, ct))
            {
                if (stream.Count == 0)
                {
                    prefill = timer.Elapsed.TotalMilliseconds;
                    timer.Restart();
                }
                stream.Add(item);
            }
            double decode = timer.Elapsed.TotalMilliseconds;
            if (stream.Count != 33 || reference is not null && !reference.SequenceEqual(stream))
                throw new ArithmeticException("Generation changed after sequence release.");
            reference ??= stream.ToArray();
            if (repeat < 0) continue;
            var (working, resident) = Memory();
            var report = new { repeat, prefill, decode, working, resident };
            reports.Add(report);
            Console.WriteLine(JsonSerializer.Serialize(report, Json));
        }
        await SaveAsync(file, new { layers = Layers, prefix, generated = 32, reports, reference }, ct);
    }

    private static async Task TrainAsync(DecoderPipeline pipeline, string output, string file, CancellationToken ct)
    {
        var initial = await pipeline.SnapshotAsync(ct);
        var rows = new[] { Sequence(385), Sequence(90, 411) };
        const double learningRate = 0.06, clip = 0.08;
        var reports = new List<object>();
        await SaveCheckpointAsync("initial", initial);
        for (int repeat = -1; repeat < 5; repeat++)
        {
            if (repeat == 0) await pipeline.RestoreAsync(initial, ct);
            var timer = Stopwatch.StartNew();
            var step = await pipeline.TrainBatchAsync(rows, learningRate, clip, ct);
            double milliseconds = timer.Elapsed.TotalMilliseconds;
            if (repeat < 0) continue;
            var (working, resident) = Memory();
            var report = new { repeat, milliseconds, step, working, resident };
            reports.Add(report);
            Console.WriteLine(JsonSerializer.Serialize(report, Json));
        }
        await SaveCheckpointAsync("final", await pipeline.SnapshotAsync(ct));
        await SaveAsync(file, new { layers = Layers, rows, learningRate, clip, reports }, ct);
        return;

        async Task SaveCheckpointAsync(string name, AdapterSnapshot snapshot)
        {
            await using var stream = File.Open(Path.Combine(output, name + ".safetensors"), FileMode.CreateNew);
            await stream.WriteAsync(snapshot.Stages.Single(), ct);
        }
    }

    private static async Task SaveAsync(string file, object data, CancellationToken ct)
    {
        await using var stream = File.Open(file, FileMode.CreateNew);
        await JsonSerializer.SerializeAsync(stream, data, Json, ct);
    }
}
