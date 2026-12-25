using System.Diagnostics;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.ExecutionTests;

internal static class PlacementBenchmarks
{
    private sealed record Scenario(TransformerShape Shape, Workload Job, WorkerOffer[] PCs, int Requested);
    private sealed record Sample(double Duration, long Allocated, double Projected);

    internal static void Run()
    {
        const long mib = 1 << 20;
        var random = new Random(67837);
        var shape = new TransformerShape(28, 1024, 3072, 16, 8, 64, 151936, 4096,
            true, false, 1_000_000, 1e-6, QueryKeyNorm: true);
        foreach (int count in new[] { 2, 3, 4, 8, 32, 96 })
        {
            var samples = new List<(Sample Before, Sample After)>();
            var legacy = new PlacementOptions(InferenceSequences: 4, EstimatedInputTokens: 210, SearchSteps: 0);
            var proposed = legacy with { SearchSteps = new PlacementOptions().SearchSteps };
            for (int i = -4; i < 32; ++i)
            {
                var job = new Workload(256, 64, ConcurrentSequences: random.Next(1, 5), Frames: random.Next(5, 65),
                    ReturnToEmbedding: true, SourceWeightBytes: 2);
                var offers = Enumerable.Range(0, count).Select(k =>
                {
                    int start = random.Next(0, shape.Layers);
                    var cached = new LayerRange(start, random.Next(1, shape.Layers - start + 1));
                    return new WorkerOffer($"pc{k}", random.Next(1800, 3400) * mib, random.Next(8, 84) * 1e9,
                        random.Next(2, 125) * 1e6, random.Next(1, 44) / 1000d, Cached: i % 2 == 0,
                        CachedRange: i % 2 != 0 ? cached : null);
                }).ToArray();
                var test = new Scenario(shape, job, offers, i % 3 == 0 ? 0 : Math.Min(count, Math.Abs(i) % 4 + 2));
                bool reverse = (i & 2) != 0;
                var first = Measure(test, reverse ? proposed : legacy);
                var second = Measure(test, reverse ? legacy : proposed);
                if (i >= 0) samples.Add(reverse ? (second, first) : (first, second));
            }
            var delta = samples.Select(s => (1 - s.After.Projected / s.Before.Projected) * 100).Order().ToArray();
            if (delta[0] < -1e-7) throw new InvalidOperationException($"Worse estimated time for {count} offers: {delta[0]}%.");
            Console.WriteLine($"PASS {count} PCs / {samples.Count} trials, projected improvements={delta.Count(d => d > .0001)}, " +
                $"median gain={delta[delta.Length / 2]:F2}%, max={delta[^1]:F2}%.");
            Report("proposals", samples.Select(s => s.Before).ToArray());
            Report("adaptive", samples.Select(s => s.After).ToArray());
        }
    }

    private static Sample Measure(Scenario test, PlacementOptions options)
    {
        long start = Stopwatch.GetTimestamp(), bytes = GC.GetAllocatedBytesForCurrentThread();
        var result = PipelinePlanner.Plan(test.Shape, test.Job, test.PCs, test.Requested, options);
        return new(Stopwatch.GetElapsedTime(start).TotalMilliseconds, GC.GetAllocatedBytesForCurrentThread() - bytes,
            result.ProjectedSeconds);
    }

    private static void Report(string mode, Sample[] samples)
    {
        var time = samples.Select(s => s.Duration).Order().ToArray();
        Console.WriteLine($"  {mode} p50={time[time.Length / 2]:F3} ms p95={time[(int)(.95 * time.Length)]:F3} ms " +
            $"max={time[^1]:F3} ms allocated={samples.Average(s => s.Allocated) / 1024:F1} KiB");
    }
}
