using System.Diagnostics;
using System.Text.Json;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;
using static TorchSharp.torch;

namespace InfiniteGPU.KernelTests;

internal static partial class ExpertChecks
{
    internal static async Task BenchmarkAsync(string file, CancellationToken ct)
    {
        var model = await GgufArchive.OpenAsync(file, 64 << 20, ct);
        var config = model.Config;
        var geometry = config.Experts ?? throw new InvalidDataException("A sparse GGUF decoder is required.");
        int layer = geometry.Pattern.IndexOf('e');
        var job = new Workload(32, 16, ReturnToEmbedding: config.TieWordEmbeddings,
            SourceWeightBytes: config.SourceWeightBytes) { StreamWeights = true };
        var definition = new StageDefinition(config, job, new(layer, 1));
        using var guard = inference_mode();
        using var scope = NewDisposeScope();
        using var weights = new StageWeights(model, definition, CPU, ct);
        var route = new ExpertFeedForward(weights, geometry, layer, null, null);
        foreach (int tokens in new[] { 1, 16 })
        {
            var input = randn(tokens, config.HiddenSize);
            double[] times = new double[11];
            int iterations = tokens == 1 ? 12 : 4;
            double norm = 0;
            long allocated = 0;
            for (int batch = -2; batch < times.Length; ++batch)
            {
                ct.ThrowIfCancellationRequested();
                long bytes = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                for (int repetition = 0; repetition < iterations; ++repetition)
                {
                    using var pass = NewDisposeScope();
                    var result = route.Forward(input, ct);
                    if (batch == -1) norm = result.norm().item<float>();
                }
                if (batch < 0) continue;
                times[batch] = Stopwatch.GetElapsedTime(start).TotalMilliseconds / iterations;
                allocated += GC.GetAllocatedBytesForCurrentThread() - bytes;
            }
            Array.Sort(times);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                file = Path.GetFileName(file), tokens, norm, medianMs = times[times.Length / 2],
                bestMs = times[0], managedPerPass = allocated / (iterations * times.Length)
            }));
        }
    }
}
