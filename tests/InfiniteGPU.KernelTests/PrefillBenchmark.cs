using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;
using static TorchSharp.torch;

namespace InfiniteGPU.KernelTests;

/// <summary>Same resident stages and exact same messages. Compare serial prompt chunks to bounded overlap.</summary>
internal static class PrefillBenchmark
{
    private const int Budget = 750 << 20;
    private const string Question = "The capital city of France is";

    public static async Task RunAsync(string directory, int tokens, int chunk, int layers, int bytes, int trials,
        CancellationToken ct)
    {
        if (tokens is < 16 or > 2048 || chunk < 2 || chunk >= tokens || layers is < 2 or > 30 ||
            bytes is not (2 or 4) || bytes == 4 && layers > 10 || trials is < 1 or > 9)
            throw new ArgumentException("Expected 16..2048 tokens, 2..30 layers (FP32 up to 10), 1..9 trials.");
        var config = DecoderConfig.Read(directory);
        if (config.Shape is not { Heads: 9, KeyValueHeads: 3, HeadWidth: 64, Vocabulary: 49152, Layers: 30, Tied: true })
            throw new InvalidDataException("A local SmolLM2 135M model is required.");
        using var tokenizer = new DecoderTokenizer(directory);
        var suffix = tokenizer.Encode(Question);
        var line = tokenizer.Encode("The capital of France is Paris. The largest planet in the Solar System is Jupiter.\n");
        var prompt = new int[tokens];
        for (int i = tokens - suffix.Length - 1; i >= 0; --i)
            prompt[i] = line[line.Length - 1 - (tokens - suffix.Length - 1 - i) % line.Length];
        suffix.CopyTo(prompt, tokens - suffix.Length);

        using var file = File.OpenRead(Path.Combine(directory, "model.safetensors"));
        string hash = Convert.ToHexString(await SHA256.HashDataAsync(file, ct));
        if (hash != "80521B40281D6CE74E35C9282C22539E75AA0AC8578892B2A59955EF78D55DA1")
            throw new InvalidDataException("Unexpected source weights.");
        var weights = new SafeTensorArchive(directory);
        config = config with { NumHiddenLayers = layers };
        var job = new Workload(tokens, chunk, 1, WeightBytes: bytes, ReturnToEmbedding: true, SourceWeightBytes: 2);
        var first = new StageDefinition(config, job, new LayerRange(0, layers / 2));
        var last = new StageDefinition(config, job, new LayerRange(layers / 2, layers - layers / 2));
        var meter = new Activity();
        await using var a = new Stage(new DecoderStage(first, weights, Budget, ct: ct), meter);
        await using var b = new Stage(new DecoderStage(last, weights, Budget, ct: ct), meter);
        await using var pipe = new DecoderPipeline([a, b]);
        long idle = Tensor.TotalCount;
        int blocks = (tokens + chunk - 1) / chunk;
        var timings = new[] { new double[trials], new double[trials] };
        long payload = 0;
        PredictedToken? reference = null;
        int overlap = 0;
        for (int i = -1; i < trials; ++i)
        for (int j = 0; j < 2; ++j)
        {
            int variant = (i + 1 + j) % 2;
            ct.ThrowIfCancellationRequested();
            meter.Clear();
            long begin = Stopwatch.GetTimestamp();
            PredictedToken value = variant == 0 ? await SerialAsync() : await BatchAsync();
            if (i >= 0) timings[variant][i] = Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
            if (variant == 1) overlap = Math.Max(overlap, meter.Peak);
            reference ??= value;
            if (reference != value || meter.Calls != 2 * blocks + 3 || meter.Peak > variant + 1 ||
                meter.Busy != 0 || Tensor.TotalCount != idle || meter.Bytes != (long)(tokens + 1) * config.HiddenSize * sizeof(float))
                throw new ArithmeticException("Prefill changed prediction, request count, traffic, or resource ownership.");
            payload = meter.Bytes;
        }
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            hash, layers, bytes, threadsPerStage = 1, stages = 2, tokens, chunk, blocks, overlap, payload,
            extraBuffers = DecoderPipeline.PrefillBufferBytes(config.Shape, job, 2),
            question = Question, next = tokenizer.Decode([reference!.Id]), reference,
            serialMs = timings[0], overlappedMs = timings[1],
            medianRatio = timings[0].Order().ElementAt(trials / 2) / timings[1].Order().ElementAt(trials / 2)
        }));
        return;

        async Task<PredictedToken> BatchAsync()
        {
            await foreach (var item in pipe.GenerateBatchAsync([prompt], 1, ct))
            {
                if (!item.Final || item.Sequence != 0 || item.Position != 0)
                    throw new InvalidOperationException("Unexpected prefill output.");
                return item.Token;
            }
            throw new InvalidDataException("Missing token.");
        }

        // Baseline performs the same ordered calls on the same pair of stages, waiting for the
        // final stage after each chunk. No extra scheduling, artificial delay or second model.
        async Task<PredictedToken> SerialAsync()
        {
            var id = Guid.NewGuid();
            try
            {
                DecoderReply? result = null;
                for (int position = 0; position < tokens; position += chunk)
                {
                    int length = Math.Min(tokens - position, chunk);
                    var x = await a.RunAsync(new DecoderRequest(DecoderOp.Decode, id, position,
                        Tokens: prompt.AsSpan(position, length).ToArray()), ct);
                    result = await b.RunAsync(new DecoderRequest(DecoderOp.Decode, id, position,
                        Activations: x.Activations, SkipProjection: position + length < tokens), ct);
                }
                var head = await a.RunAsync(new DecoderRequest(DecoderOp.Project, id, tokens,
                    Activations: result!.Activations), ct);
                return new(head.TokenId, head.Score);
            }
            finally
            {
                await a.RunAsync(new(DecoderOp.Release, id), CancellationToken.None);
                await b.RunAsync(new(DecoderOp.Release, id), CancellationToken.None);
            }
        }
    }

    private sealed class Activity
    {
        public int Calls, Peak, Busy;
        public long Bytes;
        public void Clear() => (Calls, Peak, Busy, Bytes) = (0, 0, 0, 0);
    }

    private sealed class Stage(DecoderStage native, Activity stats) : IDecoderStage
    {
        public StageDefinition Definition => native.Definition;
        public async ValueTask<DecoderReply> RunAsync(DecoderRequest request, CancellationToken ct)
        {
            lock (stats)
            {
                stats.Calls++;
                stats.Peak = Math.Max(stats.Peak, ++stats.Busy);
                stats.Bytes += (long)(request.Activations?.Length ?? 0) * sizeof(float);
            }
            try { return await native.RunAsync(request, ct); }
            finally { lock (stats) stats.Busy--; }
        }
        public ValueTask DisposeAsync() => native.DisposeAsync();
    }
}
