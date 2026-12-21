using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Node;
using Microsoft.Extensions.Configuration;

namespace InfiniteGPU.LoraTests;

/// <summary>Same tokenizer, weights, ordered examples and supervised token count for each placement.</summary>
internal static class LanguageBenchmark
{
    private static readonly string[] Examples =
    [
        "Water freezes at zero degrees Celsius. The capital city of France is Paris.",
        "The largest planet of the solar system is Jupiter. Earth revolves around the Sun.",
        "In winter, water can turn into ice when the weather is cold enough.",
        "The first letters in the English alphabet are A, B and C. The last letter is Z.",
        "A triangle has three sides. A square has four equal sides and four right angles.",
        "The capital of Japan is Tokyo and the capital city of Italy is Rome.",
        "A week has seven days. The day after Monday is Tuesday. The day before Sunday is Saturday.",
        "The Pacific Ocean is the largest ocean on Earth. The Atlantic Ocean lies between America and Europe."
    ];
    private static readonly string[] Holdout =
    [
        "At sea level the freezing point of water is zero degrees Celsius.",
        "Paris is the capital of France. Rome is the capital of Italy."
    ];
    private const string Prompt = "Water freezes at zero degrees";
    private const double Rate = .05;
    private const double MaxNorm = 1;
    private sealed record Scenario(int Processes, int Threads, int Window);
    private sealed record Reference(StepReport[] Reports, float[] Weights, double Loss, double HoldoutLoss);
    private static readonly Scenario[] Cases =
    [
        new(1, 1, 1), new(1, 4, 1), new(2, 1, 1), new(2, 1, 4), new(3, 1, 1),
        new(3, 1, 4), new(4, 1, 1), new(4, 1, 4), new(2, 2, 4)
    ];

    internal static ComputeOptions Settings(int threads) => new()
    {
        ContextTokens = 128, PrefillChunkTokens = 32, MaxInflight = 4,
        Threads = threads, MemoryCeilingMiB = 1024, WeightCacheMiB = 768,
        MaxFrameMiB = 16, ChunkKiB = 256, OperationTimeoutSeconds = 120, ConnectTimeoutSeconds = 60
    };

    internal static async Task RunAsync(IConfiguration config, CancellationToken ct)
    {
        if (config["model"] is not { } directory || config["cache"] is null || config["device"] is not (null or "cpu"))
            throw new ArgumentException("Expected --model <local HF folder> --cache <dedicated temporary folder>.");
        var trials = config.GetValue("trials", 3);
        var steps = config.GetValue("steps", 2);
        var chunks = (config["chunks"] ?? "32").Split(',').Select(int.Parse).Distinct().ToArray();
        var scenarioIds = (config["cases"] ?? "0,1,2,3,4,5,6,7,8").Split(',').Select(int.Parse).ToArray();
        if (trials is < 1 or > 20 || steps is < 1 or > 100 || chunks.Any(x => x is < 1 or > 128) ||
            scenarioIds.Any(id => (uint)id >= Cases.Length))
            throw new ArgumentException("Invalid trials, steps or case index.");
        var model = DecoderConfig.Read(directory);
        var source = new SafeTensorArchive(directory);
        using var tokenizer = new DecoderTokenizer(directory);
        var catalog = await WeightCatalog.BuildAsync(source, model.Shape, ct);
        var sequences = Examples.Select(example => tokenizer.Encode(example)).ToArray();
        var validation = Holdout.Select(example => tokenizer.Encode(example)).ToArray();
        var supervised = sequences.Sum(x => x.Length - 1);
        var referenceChunk = sequences.Concat(validation).Max(x => x.Length - 1);
        var export = config["verify-folder"] is { } path ? Directory.CreateDirectory(path) : null;
        if (chunks.Any(x => x < referenceChunk))
            throw new ArgumentException("All training and held-out examples must fit each chunk limit.");
        var checkpoint = Path.Combine(directory, "model.safetensors");
        string? sha256 = null;
        if (File.Exists(checkpoint))
        {
            await using var file = File.OpenRead(checkpoint);
            sha256 = Convert.ToHexString(await SHA256.HashDataAsync(file, ct));
        }
        if (export is not null)
        {
            await using var metadata = File.Open(Path.Combine(export.FullName, "validation.json"), FileMode.CreateNew);
            await JsonSerializer.SerializeAsync(metadata, new { sha256, sequences, validation, prompt = tokenizer.Encode(Prompt),
                steps, rate = Rate, maxNorm = MaxNorm }, cancellationToken: ct);
        }
        Write(new { model.ModelType, model.NumHiddenLayers, model.HiddenSize, model.VocabSize, sha256,
            examples = sequences.Length, tokens = sequences.Select(x => x.Length - 1), supervised, steps, trials, chunks,
            rate = Rate, maxGradientNorm = MaxNorm, prompt = Prompt,
            source = "Separate CPU processes, WebSocket loopback. Startup, warmup, restore, validation and snapshots outside training times." });

        Reference? reference = null;
        var cases = chunks.SelectMany(chunk => scenarioIds.Select(id => (id, chunk)));
        foreach (var (id, chunk) in cases.Prepend((-1, referenceChunk)))
        {
            var scenario = Cases[Math.Max(0, id)];
            var timer = Stopwatch.StartNew();
            var options = Settings(scenario.Threads);
            options.PrefillChunkTokens = chunk;
            options.Validate();
            long memory = options.MemoryCeilingMiB * 1048576L;
            var job = new Workload(options.ContextTokens, options.PrefillChunkTokens, scenario.Window, AdapterRank: 4,
                Frames: sequences.Length, ReturnToEmbedding: model.TieWordEmbeddings, SourceWeightBytes: model.SourceWeightBytes);
            var offers = Enumerable.Range(0, scenario.Processes).Select(i =>
                new WorkerOffer($"local-{i}", memory, 1e10, 1e9, 0)).ToArray();
            var plan = PipelinePlanner.Plan(model.Shape, job, offers, scenario.Processes);
            await using var pool = await ProcessPool.StartAsync(config, options, scenario.Processes, ct);
            var stages = await pool.LoadAsync(model, job, plan, catalog, ct);
            var probe = new PipelineProbe();
            await using var pipeline = new DecoderPipeline(stages.Select(s => new StageProbe(s, probe)));
            Write(new { id, chunk, scenario, layers = plan.Stages.Select(s => s.Layers.Count),
                projectedPeak = plan.Stages.Select(s => s.PeakBytes), startup = timer.Elapsed.TotalSeconds });
            var baseline = await pipeline.SnapshotAsync(ct);
            var warmup = await pipeline.TrainBatchAsync(sequences, Rate, MaxNorm, ct);
            if (warmup.Examples != supervised || warmup.Version != 1)
                throw new InvalidDataException("Incorrect warm-up supervision or version.");
            if (id == -1)
            {
                if (probe.PackedSequences != 0) throw new InvalidDataException("Expected ungrouped reference.");
                if (export is not null) await ExportAsync(export, "initial", baseline, ct);
                await pipeline.RestoreAsync(baseline, ct);
                var test = await pipeline.TrainBatchAsync(validation, Rate, MaxNorm, ct);
                Write(new { initialLoss = warmup.Loss, initialValidationLoss = test.Loss });
            }
            for (var trial = 0; trial < (id == -1 ? 1 : trials); ++trial)
            {
                await pipeline.RestoreAsync(baseline, ct);
                var reports = new StepReport[steps];
                var before = stages.Sum(s => s.SentBytes + s.ReceivedBytes);
                probe.Clear();
                timer.Restart();
                for (var step = 0; step < steps; ++step)
                    reports[step] = await pipeline.TrainBatchAsync(sequences, Rate, MaxNorm, ct);
                var seconds = timer.Elapsed.TotalSeconds;
                var wireBytes = stages.Sum(s => s.SentBytes + s.ReceivedBytes) - before;
                var overlap = probe.Peak;
                var mixed = probe.Mixed;
                var frames = probe.Frames;
                var packedSequences = probe.PackedSequences;
                var maxFrameTokens = probe.MaxTokens;
                if (probe.Active != 0 || overlap > Math.Min(scenario.Window, scenario.Processes) ||
                    maxFrameTokens > chunk || frames < steps || frames > sequences.Length * steps ||
                    scenario.Window > 1 && frames > steps && overlap < 2 ||
                    scenario.Window > 1 && frames > 2 * steps && mixed == 0)
                    throw new InvalidOperationException("The schedule violated its overlap or concurrency limits.");
                var saved = await pipeline.SnapshotAsync(ct);
                if (trial == 0 && export is not null) await ExportAsync(export, $"result-{chunk}-{id}", saved, ct);
                var weights = AdapterWeights.Read(saved);
                // Evaluate the losses before the extra probe updates, then discard both probe updates.
                var post = await pipeline.TrainBatchAsync(sequences, Rate, MaxNorm, ct);
                await pipeline.RestoreAsync(saved, ct);
                var held = await pipeline.TrainBatchAsync(validation, Rate, MaxNorm, ct);
                await pipeline.RestoreAsync(saved, ct);
                var predicted = new List<int>();
                await foreach (var token in pipeline.GenerateAsync(tokenizer.Encode(Prompt), 1, ct))
                    predicted.Add(token.Id);
                reference ??= new(reports, weights, post.Loss, held.Loss);
                var error = AdapterWeights.Compare(reference.Weights, weights, 2e-5);
                var lossDelta = reports.Zip(reference.Reports, (a, b) => Math.Abs(a.Loss - b.Loss)).Max();
                var normDelta = reports.Zip(reference.Reports, (a, b) => Math.Abs(a.GradientNorm - b.GradientNorm)).Max();
                if (lossDelta > 2e-4 || normDelta > 5e-3 || Math.Abs(post.Loss - reference.Loss) > 2e-4 ||
                    Math.Abs(held.Loss - reference.HoldoutLoss) > 2e-4 || reports[^1].Version != steps ||
                    reports.Any(r => r.Examples != supervised) || !(post.Loss < warmup.Loss))
                    throw new InvalidDataException("Incompatible loss, norm or token count between placements.");
                Write(new { id, trial, chunk, scenario, seconds, tokensPerSecond = supervised * steps / seconds,
                    overlap, mixed, frames, packedSequences, maxFrameTokens, wireBytes, reports, postLoss = post.Loss,
                    validationLoss = held.Loss,
                    lossDelta, normDelta, parameters = weights.Length, maxAdapterError = error,
                    adapterSha256 = AdapterWeights.Digest(weights), generated = tokenizer.Decode(predicted) });
            }
        }
    }

    private static async Task ExportAsync(DirectoryInfo folder, string name, AdapterSnapshot snapshot, CancellationToken ct)
    {
        var output = folder.CreateSubdirectory(name);
        for (var index = 0; index < snapshot.Stages.Count; ++index)
        {
            await using var file = File.Open(Path.Combine(output.FullName, $"stage-{index}.safetensors"), FileMode.CreateNew);
            await file.WriteAsync(snapshot.Stages[index], ct);
        }
    }

    private static void Write<T>(T value) => Console.WriteLine(JsonSerializer.Serialize(value, JsonSerializerOptions.Web));
}
