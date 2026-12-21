using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;
using static TorchSharp.torch;

namespace InfiniteGPU.KernelTests;

/// <summary>Full SmolLM2 model, disjoint CPU stages in one process. No network latency or repeated model loads.</summary>
internal static class BatchBenchmark
{
    private const int Budget = 1024 * 1024 * 1024;
    private static readonly string[] Text =
    [
        "Water freezes at zero degrees", "The capital city of France is", "An oxygen molecule contains",
        "The largest planet in the solar system is", "A computer uses a keyboard to",
        "The chemical symbol for gold is", "The first day of the week is", "The opposite of hot is"
    ];

    public static async Task RunAsync(string directory, int stages, int rows, int tokens, int trials,
        int[] windows, int threads, CancellationToken ct)
    {
        if (stages is < 1 or > 4 || stages * threads > 4 || rows is < 1 or > 8 || tokens is < 1 or > 32 ||
            trials is < 1 or > 10 || windows.Length == 0 || windows.Any(n => n is < 0 or > 4) ||
            windows.Length != windows.Distinct().Count())
            throw new ArgumentException("Unsupported CPU batch benchmark settings.");
        var config = DecoderConfig.Read(directory);
        if (config.Shape is not { Heads: 9, KeyValueHeads: 3, HeadWidth: 64, Vocabulary: 49152, Layers: 30, Tied: true })
            throw new InvalidDataException("This benchmark requires the SmolLM2 135M weights.");
        using var tokenizer = new DecoderTokenizer(directory);
        int[][] prompts = Text.Take(rows).Select(tokenizer.Encode).ToArray();
        using var weightsFile = File.OpenRead(Path.Combine(directory, "model.safetensors"));
        string hash = Convert.ToHexString(await SHA256.HashDataAsync(weightsFile, ct));
        if (hash != "80521B40281D6CE74E35C9282C22539E75AA0AC8578892B2A59955EF78D55DA1")
            throw new InvalidDataException("Unexpected source weights.");
        var weights = new SafeTensorArchive(directory);
        int capacity = Math.Max(1, windows.Max());
        var job = new Workload(64, 16, capacity, Frames: tokens * rows, ReturnToEmbedding: true, SourceWeightBytes: 2);
        var offers = Enumerable.Range(0, stages).Select(i =>
            new WorkerOffer($"local-{i}", Budget, 8e9, 10e9, 0)).ToArray();
        var placement = PipelinePlanner.Plan(config.Shape, job, offers, stages);
        var actual = new List<IDecoderStage>();
        var launch = Stopwatch.StartNew();
        try
        {
            foreach (var target in placement.Stages)
            {
                ct.ThrowIfCancellationRequested();
                actual.Add(new DecoderStage(new StageDefinition(config, job, target.Layers), weights, Budget, ct: ct));
            }
            double startup = launch.Elapsed.TotalSeconds;
            long idleTensors = Tensor.TotalCount;
            var reference = await RunCaseAsync(actual, prompts, tokens, 0, ct);
            if (capacity > 1)
                await RunCaseAsync(actual, prompts.Take(capacity).ToArray(), Math.Min(2, tokens), capacity, ct);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                source = "SmolLM2-135M full FP32, distinct resident CPU stages in one process",
                sha256 = hash, threads, windows, trials, tokens, rows, startup, idleTensors,
                layers = placement.Stages.Select(s => s.Layers.Count),
                reference = reference.Tokens.Select((row, i) => new
                {
                    prompt = Text[i], input = prompts[i], output = row.Select(x => x.Id), scores = row.Select(x => x.Score),
                    next = tokenizer.Decode([row[0].Id]), continuation = tokenizer.Decode(row.Select(x => x.Id))
                })
            }));
            for (int trial = 0; trial < trials; ++trial)
            for (int offset = 0; offset < windows.Length; ++offset)
            {
                ct.ThrowIfCancellationRequested();
                int window = windows[(offset + trial) % windows.Length];
                var run = await RunCaseAsync(actual, prompts, tokens, window, ct);
                if (Tensor.TotalCount != idleTensors) throw new InvalidOperationException("The released batch retained tensors.");
                float error = 0;
                for (int i = 0; i < prompts.Length; ++i)
                {
                    var expected = reference.Tokens[i];
                    var generated = run.Tokens[i];
                    if (generated.Count != expected.Count) throw new InvalidDataException("Inconsistent sequence length.");
                    for (int j = 0; j < expected.Count; ++j)
                    {
                        if (generated[j].Id != expected[j].Id) throw new InvalidDataException("Changed greedy output.");
                        error = Math.Max(error, Math.Abs(generated[j].Score - expected[j].Score));
                    }
                }
                if (!float.IsFinite(error) || error > 1e-4) throw new InvalidDataException("Inconsistent batch scores.");
                int produced = run.Tokens.Sum(row => row.Count);
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    trial, offset, window, produced, run.Seconds, run.First, run.LastFirst, run.Peak,
                    run.ActivationBytes, tokensPerSecond = produced / run.Seconds, maximumScoreError = error
                }));
            }
        }
        finally
        {
            foreach (var stage in actual) await stage.DisposeAsync();
        }
    }

    private static async Task<Run> RunCaseAsync(List<IDecoderStage> stages, int[][] prompts, int maxTokens,
        int window, CancellationToken ct)
    {
        var meter = new Meter();
        int limit = Math.Max(1, window);
        var views = stages.Select(stage => new View(stage, limit, meter)).ToArray();
        await using var model = new DecoderPipeline(views);
        var output = prompts.Select(_ => new List<PredictedToken>(maxTokens)).ToArray();
        var first = new double[prompts.Length];
        var done = new bool[prompts.Length];
        var timer = Stopwatch.StartNew();
        if (window == 0)
        {
            for (int row = 0; row < prompts.Length; row++)
            {
                await foreach (var token in model.GenerateAsync(prompts[row], maxTokens, ct))
                {
                    if (output[row].Count == 0) first[row] = timer.Elapsed.TotalSeconds;
                    output[row].Add(token);
                }
                done[row] = output[row].Count != 0;
            }
        }
        else
        {
            await foreach (var item in model.GenerateBatchAsync(prompts, maxTokens, ct))
            {
                int row = item.Sequence;
                if (done[row] || item.Position != output[row].Count)
                    throw new InvalidDataException("Out-of-order generated token.");
                if (output[row].Count == 0) first[row] = timer.Elapsed.TotalSeconds;
                output[row].Add(item.Token);
                done[row] = item.Final;
            }
        }
        double elapsed = timer.Elapsed.TotalSeconds;
        if (done.Any(value => !value) || views.Any(view => view.Active != 0))
            throw new InvalidOperationException("Unfinished batch or live KV cache.");
        return new(output, elapsed, first.Min(), first.Max(), meter.Peak, meter.Bytes);
    }

    private sealed record Run(List<PredictedToken>[] Tokens, double Seconds, double First, double LastFirst,
        int Peak, long ActivationBytes);

    private sealed class Meter
    {
        public long Bytes;
        public int Peak { get; private set; }
        private int _running;
        public void Enter() { lock (this) Peak = Math.Max(Peak, ++_running); }
        public void Exit() { lock (this) _running--; }
    }

    // Only the coordinator window varies. These non-owning views share the same warm weights and
    // advertise a capacity no greater than the physical stage. Cases never run concurrently.
    private sealed class View(IDecoderStage inner, int capacity, Meter meter) : IDecoderStage
    {
        public StageDefinition Definition { get; } = inner.Definition with
        {
            Workload = inner.Definition.Workload with { ConcurrentSequences = capacity }
        };
        private readonly HashSet<Guid> _sessions = [];
        private int _inside;
        public int Active => _sessions.Count;

        public async ValueTask<DecoderReply> RunAsync(DecoderRequest request, CancellationToken ct)
        {
            if (Interlocked.Exchange(ref _inside, 1) != 0) throw new InvalidOperationException("Overlapping calls to one stage.");
            bool work = request.Op is DecoderOp.Decode or DecoderOp.Project;
            if (work) meter.Enter();
            try
            {
                if (request is { Op: DecoderOp.Decode, Position: 0 } &&
                    (!_sessions.Add(request.Session) || _sessions.Count > capacity))
                    throw new InvalidOperationException("KV admission limit exceeded.");
                var result = await inner.RunAsync(request, ct);
                if (request.Op == DecoderOp.Release) _sessions.Remove(request.Session);
                if (result.Activations != null)
                    Interlocked.Add(ref meter.Bytes, result.Activations.LongLength * sizeof(float));
                return result;
            }
            finally
            {
                if (work) meter.Exit();
                Volatile.Write(ref _inside, 0);
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
