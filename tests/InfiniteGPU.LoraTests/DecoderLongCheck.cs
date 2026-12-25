using System.Diagnostics;
using System.Runtime.Versioning;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.LoraTests;

/// <summary>Replay the prompt from NativeTests delta-long on two isolated stages under their exact planned limits.</summary>
[SupportedOSPlatform("windows")]
internal static class DecoderLongCheck
{
    internal static async Task RunAsync(string directory, int length, int chunk, int[] expected, bool measure, CancellationToken ct)
    {
        var config = DecoderConfig.Read(directory, archive: new SafeTensorArchive(directory));
        var shape = config.Shape;
        if (length < 1 || expected.Length < 1 || length + (long)expected.Length - 1 > shape.Context)
            throw new InvalidDataException("A valid prompt and expected tokens are required.");
        int[] prompt = new int[length];
        var random = new Random(710);
        for (int i = 0; i < length; ++i) prompt[i] = random.Next(shape.Vocabulary);
        var job = new Workload(checked(length + expected.Length - 1), chunk, Frames: expected.Length,
            InferenceOnly: true, ReturnToEmbedding: shape.Tied, SourceWeightBytes: config.SourceWeightBytes)
            { StreamWeights = true };
        WorkerOffer[] offers = [new("a", 768L << 20, 12e9, 60e6, .001, false),
            new("b", 768L << 20, 9.5e9, 40e6, .001, false)];
        var plan = PipelinePlanner.Plan(shape, job, offers, 2, new(EstimatedInputTokens: length));
        var stages = plan.Stages.Select(s => new StageDefinition(config, job, s.Layers)).ToArray();
        Console.WriteLine($"{length} positions, {string.Join('+', stages.Select(s => s.Layers.Count))} layers, " +
            $"chunk {chunk}, planned {string.Join('/', stages.Select(s => (s.PeakBytes + 1048575) >> 20))} MiB, strict={!measure}.");
        var watch = Stopwatch.StartNew();
        var limits = DecoderStorageFixture.Settings(job);
        if (measure) limits.MemoryCeilingMiB = checked((int)(offers.Min(o => o.MemoryBytes) >> 20));
        var isolated = await DecoderStorageFixture.OpenAsync(directory, limits, stages, false, ct, planned: !measure);
        await using var pipeline = isolated.Pipeline;
        double setup = watch.Elapsed.TotalMilliseconds;
        watch.Restart();
        var ids = new List<int>();
        try { await foreach (var token in pipeline.GenerateAsync(prompt, expected.Length, ct)) ids.Add(token.Id); }
        finally
        {
            Console.WriteLine($"Peak {string.Join('/', isolated.Sessions.Select(s => (s.PeakBytes / 1048576d).ToString("F2")))} MiB.");
        }
        if (!ids.SequenceEqual(expected))
            throw new InvalidDataException($"Changed prediction {string.Join(',', ids)} vs {string.Join(',', expected)}.");
        Console.WriteLine($"PASS {length} tokens, 2 AppContainers, ids {string.Join(',', ids)}, " +
            $"startup {setup:F0} ms, forward {watch.Elapsed.TotalSeconds:F3} s.");
    }
}
