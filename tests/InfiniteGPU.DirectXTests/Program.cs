using System.Diagnostics;
using System.Runtime.Versioning;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.DirectX;
using InfiniteGPU.Language.Transformer;
using static TorchSharp.torch;

[assembly: SupportedOSPlatform("windows10.0.19041")]

set_num_threads(1);
manual_seed(151);
const long MiB = 1024 * 1024;
static void Require(bool expected, string message)
{
    if (!expected) throw new InvalidOperationException(message);
}

using (var gpu = DirectXProjection.Open(null, 64 * MiB, 1, 8192))
{
    Console.WriteLine($"Testing hardware {gpu.Name} (LUID {gpu.Luid})");
    foreach (var dtype in new[] { ScalarType.Float32, ScalarType.BFloat16 })
    {
        foreach (int tokens in new[] { 1, 3, 5, 16, 33 })
        {
            using var scope = NewDisposeScope();
            var weight = randn(178, 98).mul_(0.03).to_type(dtype);
            var input = randn(tokens, 98).to_type(dtype);
            var grad = randn(178, tokens).to_type(dtype).t();
            Require(gpu.TryForward(input, weight, out var output), $"Forward failed: {gpu.Failure}");
            int cached = gpu.CachedMatrices;
            long bytes = gpu.MatrixBytes;
            Require(gpu.TryBackward(grad, weight, out var result), $"Backward failed: {gpu.Failure}");
            Require(cached == gpu.CachedMatrices && bytes == gpu.MatrixBytes, "Weights uploaded twice");
            var fp = weight.to_type(ScalarType.Float32);
            var oracle = input.to_type(ScalarType.Float32).mm(fp.t());
            var target = grad.to_type(ScalarType.Float32).mm(fp);
            float error = (oracle - output.to_type(ScalarType.Float32)).abs().max().item<float>();
            float backward = (target - result.to_type(ScalarType.Float32)).abs().max().item<float>();
            float tolerance = dtype == ScalarType.Float32 ? 3e-6f : 0.006f;
            Require(error < tolerance && backward < tolerance,
                $"Mismatched {dtype}, {tokens} tokens: {error:g6} and {backward:g6}");
            Console.WriteLine($"PASS {dtype} {tokens} token(s) max error {error:g4} forward {backward:g4} backward.");
        }
    }
    using var small = DirectXProjection.Open(gpu.Luid, MiB, 1);
    using var rows = zeros(600, 600);
    using var one = ones(1, 600);
    Require(!small.TryForward(one, rows, out _) && small.CachedMatrices == 0 &&
        small.ReservedBytes <= MiB && small.Failure == null, "must reject over budget");
    Console.WriteLine("PASS GPU identity, memory ceiling, transpose, split matrices and reuse.");
}

ProjectionChecks.Run();

if (args is ["--latent"])
{
    var temp = Directory.CreateTempSubdirectory("directx-latent-");
    try
    {
        InfiniteGPU.HubTests.LatentFixture.Write(temp.FullName);
        var source = new SafeTensorArchive(temp.FullName);
        var decoder = DecoderConfig.Read(temp.FullName, archive: source);
        var task = new Workload(9, 7, InferenceOnly: true);
        var definition = new StageDefinition(decoder, task, new(0, decoder.NumHiddenLayers));
        using var accelerator = DirectXProjection.Open(null, 64 * MiB, 1);
        await using var runner = new DecoderPipeline([new DecoderStage(definition, source, 512 * MiB,
            deviceExtension: accelerator)]);
        var actual = new List<PredictedToken>();
        await foreach (var item in runner.GenerateAsync([3, 12, 4, 1, 8, 7, 9], 3, default)) actual.Add(item);
        Require(actual.Select(t => t.Id).SequenceEqual([20, 8, 18]) &&
            actual.Zip(new[] { .83559883, 1.38380790, .59690320 }, (t, r) => Math.Abs(t.Score - r)).Max() < 3e-5 &&
            accelerator.ForwardCalls > 0 && accelerator.Failure == null, $"GPU mismatch: {string.Join(' ', actual)}");
        Console.WriteLine($"PASS latent FP8 with {accelerator.ForwardCalls} DirectX projections.");
    }
    finally { temp.Delete(true); }
    return;
}
if (args.Length != 1) return;
var config = DecoderConfig.Read(args[0]);
var archive = new SafeTensorArchive(args[0]);
using var tokenizer = new DecoderTokenizer(args[0]);
int[] prompt = tokenizer.Encode("Water freezes at zero degrees");
int[] example = tokenizer.Encode("Water freezes at zero degrees Celsius");
using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
var oracleValues = new Dictionary<int, double>();
foreach (var bytes in new[] { 4, 2 })
{
    var checkpoints = new List<AdapterSnapshot>();
    var reference = await RunAsync(null, bytes, checkpoints);
    using var accelerator = DirectXProjection.Open(null, 320 * MiB);
    var actual = await RunAsync(accelerator, bytes, checkpoints);
    Require(reference.Token == actual.Token && actual.Token == 20590 && actual.Last < actual.First &&
        Math.Abs(actual.First - reference.First) < (bytes == 4 ? 1e-4 : 0.04) &&
        (bytes != 4 || Math.Abs(actual.Last - reference.Last) < 1e-4) &&
        accelerator.BackwardCalls > 0 && accelerator.ForwardCalls > 0 && accelerator.Failure == null,
        $"Invalid projection {actual} expected {reference}, {accelerator.Failure}");
    Console.WriteLine($"PASS {bytes * 8} bit SmolLM2, next word {tokenizer.Decode([actual.Token])}, " +
        $"loss {actual.First:F6} -> {actual.Last:F6}, CPU {reference.First:F6} -> {reference.Last:F6}. " +
        $"GPU forward {accelerator.ForwardCalls}, backward {accelerator.BackwardCalls}, cache {accelerator.MatrixBytes} bytes.");
}

async Task<(int Token, double First, double Last)> RunAsync(DirectXProjection? extension, int width,
    List<AdapterSnapshot> checkpoints)
{
    var work = new Workload(64, 16, 1, 4, WeightBytes: width, ReturnToEmbedding: true, SourceWeightBytes: 2);
    var definition = new StageDefinition(config, work, new(0, config.NumHiddenLayers));
    var ct = deadline.Token;
    var native = new DecoderStage(definition, archive, 1200 * MiB, CPU, ct, extension);
    await using var runner = new DecoderPipeline([native]);
    int id = -1;
    var timer = Stopwatch.StartNew();
    await foreach (var token in runner.GenerateAsync(prompt, 2, ct)) if (id < 0) id = token.Id;
    // A reduced step size is also used by the inter-network BF16 run.
    double rate = width == 4 ? 0.1 : 0.04;
    var first = await runner.TrainStepAsync(example, rate, 1, ct);
    int rounds = width == 4 ? 4 : 8;
    var losses = new double[rounds];
    losses[0] = first.Loss;
    for (int step = 1; step < rounds; step++)
    {
        if (extension == null) checkpoints.Add(await runner.SnapshotAsync(ct));
        var update = await runner.TrainStepAsync(example, rate, 1, ct);
        Require(update.Version == step + 1 && double.IsFinite(update.GradientNorm) && update.GradientNorm > 0,
            "Invalid adapter gradient");
        losses[step] = update.Loss;
    }
    Console.WriteLine($"Losses {string.Join(" / ", losses.Select(l => l.ToString("F6")))}");
    Console.WriteLine($"Run {(extension == null ? "CPU" : "DirectX")}, {width * 8} bits, cold decode + train {timer.Elapsed.TotalSeconds:F2}s");
    if (extension != null)
    {
        // Compare equal weights. Independent reduced-precision SGD trajectories diverge under rounding.
        await runner.RestoreAsync(checkpoints[^1], ct);
        var paired = await runner.TrainStepAsync(example, rate, 1, ct);
        double oracleLoss = oracleValues[width];
        Console.WriteLine($"Same final CPU checkpoint: GPU loss {paired.Loss:F6}, CPU loss {oracleLoss:F6}");
        Require(paired.Version == rounds && Math.Abs(paired.Loss - oracleLoss) < (width == 4 ? 1e-4 : 0.04),
            "Loss differs at identical weights");
    }
    else oracleValues[width] = losses[^1];
    return (id, first.Loss, losses[^1]);
}
