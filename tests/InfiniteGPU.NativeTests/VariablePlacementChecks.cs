using System.Diagnostics;
using System.Text.Json;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

internal static class VariablePlacementChecks
{
    private sealed record Scenario(string Name, TransformerShape Shape, Workload Job, WorkerOffer[] PCs, int Requested, PlacementOptions Options);
    private sealed record Result(string Name, string Split, double Seconds, double ElapsedMs, long Allocated);

    internal static void Run(string path, string? baseline)
    {
        var cases = Scenarios().ToArray();
        foreach (var test in cases) _ = Measure(test);
        var results = cases.Select(test => Enumerable.Range(0, 5).Select(_ => Measure(test))
            .OrderBy(x => x.ElapsedMs).ElementAt(2)).ToArray();
        File.WriteAllText(path, JsonSerializer.Serialize(results));
        Report(results);
        if (baseline == null) return;
        var prior = JsonSerializer.Deserialize<Result[]>(File.ReadAllText(baseline))!;
        if (!prior.Select(t => t.Name).SequenceEqual(results.Select(t => t.Name)))
            throw new InvalidDataException("Mismatched placement scenarios.");
        Report(prior);
        var ratios = prior.Zip(results, (a, b) => 1 - b.Seconds / a.Seconds).Order().ToArray();
        Console.WriteLine($"Projected savings, wins={ratios.Count(r => r > 1e-8)}/{ratios.Length}, " +
            $"median={ratios[ratios.Length / 2]:P2}, mean={ratios.Average():P2}, max={ratios[^1]:P2}");
        if (ratios[0] < -1e-10) throw new InvalidDataException($"Slower projected placement ({ratios[0]:P5}).");
    }

    private static void Report(Result[] results)
    {
        var times = results.Select(x => x.ElapsedMs).Order().ToArray();
        var example = results[0];
        Console.WriteLine($"{example.Name} {example.Split}, estimated {example.Seconds:F2}s. " +
            $"Planning p50={times[times.Length / 2]:F3}ms, p95={times[(int)(.95 * times.Length)]:F3}ms, " +
            $"total={times.Sum():F3}ms, allocations mean={results.Average(x => x.Allocated) / 1024:F2}KiB.");
    }

    private static Result Measure(Scenario test)
    {
        long before = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp();
        var plan = PipelinePlanner.Plan(test.Shape, test.Job, test.PCs, test.Requested, test.Options);
        var elapsed = Stopwatch.GetElapsedTime(start);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        int cursor = 0;
        foreach (var stage in plan.Stages)
        {
            var pc = test.PCs.Single(w => w.Id == stage.Worker);
            if (stage.Layers.Start != cursor || stage.Layers.Count < 1 || stage.PeakBytes > pc.MemoryBytes ||
                PipelinePlanner.DiskBytes(test.Shape, test.Job, stage.Layers) > pc.CacheLimitBytes)
                throw new InvalidDataException(test.Name);
            cursor = stage.Layers.End;
        }
        if (cursor != test.Shape.Layers || plan.Stages.DistinctBy(s => s.Worker).Count() != plan.Stages.Count)
            throw new InvalidDataException(test.Name);
        return new(test.Name, string.Join('+', plan.Stages.Select(s => s.Worker + s.Layers.Count)),
            plan.ProjectedSeconds, elapsed.TotalMilliseconds, bytes);
    }

    private static IEnumerable<Scenario> Scenarios()
    {
        const long mib = 1 << 20;
        var sparse = new TransformerShape(40, 2048, 512, 16, 2, 256, 248320, 262144, false, false,
            1e7, 1e-6, QueryKeyNorm: true)
        {
            Delta = new(string.Concat(Enumerable.Repeat("rrra", 10)), 16, 32, 128, 4, 64, false, false)
            { RawParameters = true, Prefix = "model.language_model." },
            Experts = new(256, 8, 512, 512, new('e', 40), ExpertPacking.FusedGateUp, true, "silu",
                WeightSuffix: false, QueryKeyNorm: true)
        };
        var dense = new TransformerShape(48, 1536, 4096, 12, 4, 128, 65536, 4096, true, false, 1e6, 1e-6);
        var random = new Random(27602);
        var models = new[] { Encode(sparse, false), Encode(sparse, true), Encode(dense, true) };
        if (PipelinePlanner.ModelBytes(models[0], 2) != 69_321_230_976) throw new InvalidDataException("Incorrect sparse footprint.");
        var shared = new Workload(128, 16, Frames: 3) { StreamWeights = true }.WithTokenizer(12807982, 16);
        yield return new("Sparse35B", models[0], shared, [
            new("A", 1080 * mib, 14e9, 60e6, .001, false), new("B", 1062 * mib, 12e9, 48e6, .002, false),
            new("C", 768 * mib, 9.5e9, 35e6, .003, false), new("D", 704 * mib, 8e9, 32e6, .002, false)
        ], 4, new());
        foreach (int count in new[] { 3, 4, 8, 16, 32 })
        for (int i = 0; i < 12; i++)
        {
            var model = models[i % models.Length];
            int batch = i % 2 == 0 ? 1 : 4;
            int rank = model.Delta == null && i >= 6 ? 4 : 0;
            var options = new PlacementOptions(EstimatedInputTokens: 64, InferenceSequences: batch,
                SearchSteps: i % 2 == 0 ? 65536 : 0, ObservedLink: i % 3 == 1 ?
                (a, b) => new(4 + Math.Abs(a[0] - b[0]), 640, 3) : null);
            var job = shared with { ConcurrentSequences = batch, AdapterRank = rank,
                Frames = i % 3 == 0 ? 3 : 128, ReturnToEmbedding = model.Tied };
            var pcs = Enumerable.Range(0, count).Select(k =>
            {
                int start = random.Next(model.Layers);
                var part = new LayerRange(start, random.Next(1, model.Layers - start + 1));
                return new WorkerOffer(((char)('A' + k)).ToString(), random.Next(1000, 2000) * mib,
                    random.Next(8, 42) * 1e9, random.Next(10, 160) * 1e6, random.Next(2, 40) * .001,
                    Cached: i % 4 == 2 || i % 4 == 3 && random.Next(4) == 1,
                    CachedRange: i % 4 == 0 ? null : part, CacheLimitBytes: random.Next(34000, 64000) * mib);
            }).ToArray();
            yield return new($"{count}pc-{i}", model, job, pcs, i % 4 == 3 ? 0 : Math.Min(count, 7), options);
        }

        TransformerShape Encode(TransformerShape shape, bool mixed)
        {
            byte[] codes = WeightLayout.Enumerate(shape, new(0, shape.Layers), false).Select(Encoding).ToArray();
            return shape with { Storage = new(codes, false, mixed) };

            byte Encoding(TensorShape t)
            {
                if (t.Name.EndsWith(".linear_attn.A_log", StringComparison.Ordinal) ||
                    t.Name.EndsWith(".linear_attn.norm.weight", StringComparison.Ordinal)) return (byte)GgmlType.F32;
                if (!mixed || t.Dimensions.Length < 2 || t.Name.Contains(".conv1d.")) return (byte)GgmlType.Bf16;
                return (byte)(random.Next(4) == 0 ? GgmlType.Q8_0 : GgmlType.Q4_K);
            }
        }
    }
}
