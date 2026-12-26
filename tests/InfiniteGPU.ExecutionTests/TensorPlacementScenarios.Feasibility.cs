using System.Diagnostics;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.ExecutionTests;

internal static partial class TensorPlacementScenarios
{
    internal static void Fleet()
    {
        var m = new TransformerShape(1, 49152, 111630, 384, 96, 128, 256, 4096, true, false, 10000, 1e-5);
        var job = new Workload(1024, 32, ReturnToEmbedding: true, SourceWeightBytes: 4, Frames: 16);
        var policy = new PlacementOptions(128, 32) { AllowTensorSlices = true };
        var workers = Enumerable.Range(0, 128).Select(i => Device(i, 2)).ToArray();
        long one = PipelinePlanner.DiskBytes(m, job, new(0, 1)) / workers.Length + 1;
        // The entire unsharded file fits in aggregate. Replicated norms and
        // aligned rows cannot fit in the extra byte per PC.
        Sample("rounded capacity", workers.Select(w => w with { CacheLimitBytes = one }).ToArray(), false);
        Sample("disjoint budgets", workers.Select((w, i) => i % 2 == 0
            ? w with { MemoryBytes = job.RuntimeBytes } : w with { CacheLimitBytes = 8192 }).ToArray(), false);
        Sample("no room for KV", workers.Select(w => w with { MemoryBytes = job.RuntimeBytes + 65536 }).ToArray(), false);
        Sample("warm stable fleet", workers, true);

        void Sample(string label, WorkerOffer[] offers, bool expected)
        {
            double[] elapsed = new double[21];
            long start = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < elapsed.Length; i++)
            {
                var before = Stopwatch.GetTimestamp();
                var result = PipelinePlanner.Fit(m, job, offers, 0, policy, false, default);
                elapsed[i] = Stopwatch.GetElapsedTime(before).TotalMilliseconds;
                Require((result.Placement != null) == expected);
            }
            long bytes = (GC.GetAllocatedBytesForCurrentThread() - start) / elapsed.Length;
            Array.Sort(elapsed);
            Console.WriteLine($"PASS fleet {label}, median {elapsed[10]:F3}ms p95 {elapsed[19]:F3}ms {bytes} bytes per plan");
        }
    }

    // Generate a feasible, deliberately uneven cut first. Hide it from the planner and
    // give it only the resulting RAM and disk limits, in an unrelated device order.
    internal static void Feasibility(int seed = 95673, int trials = 100)
    {
        var random = new Random(seed);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(trials);
        int failures = 0;
        foreach (bool vocabulary in new[] { false, true })
        foreach (int margin in new[] { 10, 1, 0 })
        {
            double[] elapsed = new double[trials];
            int failed = 0, tiedFailures = 0;
            for (int test = 0; test < trials; ++test)
            {
                int keys = 1 << random.Next(2, 5), group = 1 << random.Next(0, 3);
                int count = random.Next(2, Math.Min(keys, 6) + 1);
                int width = 64 * group * keys;
                var model = new TransformerShape(1, width, random.Next(16, 64) * 128, keys * group, keys, 64,
                    random.Next(64, 256) * 64, 16384, test % 2 == 0, false, 10000, 1e-5);
                var work = new Workload(random.Next(32, 16384), 32, WeightBytes: 4, SourceWeightBytes: 2,
                    ReturnToEmbedding: model.Tied, RuntimeBytes: 32L << 20);
                var attention = Cuts(keys);
                var ffn = Cuts(model.Expansion);
                var tokens = vocabulary ? Cuts(model.Vocabulary) : new int[count + 1];
                var workers = new WorkerOffer[count];
                var ranges = new LayerRange[count];
                for (int i = 0; i < count; ++i)
                {
                    int heads = attention[i + 1] - attention[i];
                    var slice = new TensorSlice(i, count, attention[i] * group, heads * group,
                        attention[i], heads, ffn[i], ffn[i + 1] - ffn[i])
                        { FirstToken = tokens[i], TokenCount = tokens[i + 1] - tokens[i] };
                    var range = ranges[i] = new(0, 1) { Slice = slice };
                    long ram = PipelinePlanner.EstimateBytes(model, work, range);
                    long disk = PipelinePlanner.DiskBytes(model, work, range);
                    workers[i] = Device(i, random.Next(1, 32)) with
                    {
                        MemoryBytes = ram + (ram - work.RuntimeBytes) * margin / 100,
                        CacheLimitBytes = disk + disk * margin / 100,
                        LinkBytesPerSecond = random.Next(1, 100) * 1e6
                    };
                }
                TensorSlice.ValidateGroup(model, work, ranges);
                random.Shuffle(workers);
                long start = Stopwatch.GetTimestamp();
                PipelinePlacement? plan = null;
                try
                {
                    plan = PipelinePlanner.Plan(model, work, workers, count, new(count, 64) { AllowTensorSlices = true });
                }
                catch (InvalidOperationException ex) when (ex.Message.StartsWith("Insufficient memory", StringComparison.Ordinal))
                {
                    failed++;
                    if (model.Tied) tiedFailures++;
                    if (Environment.GetEnvironmentVariable("IGPU_FIT_TRACE") == "1")
                        Console.WriteLine($"miss {test} tied={model.Tied} heads={keys} group={group} context={work.ContextTokens} " +
                            $"k={string.Join(',', attention)} n={string.Join(',', ffn)} t={string.Join(',', tokens)}");
                }
                elapsed[test] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (plan == null) continue;
                var pieces = plan.Stages.Select(s => s.Layers).ToArray();
                TensorSlice.ValidateGroup(model, work, pieces);
                foreach (var rank in plan.Stages)
                {
                    var offer = workers.Single(o => o.Id == rank.Worker);
                    Require(rank.PeakBytes <= offer.MemoryBytes &&
                        PipelinePlanner.DiskBytes(model, work, rank.Layers) <= offer.CacheLimitBytes);
                }

                int[] Cuts(int max)
                {
                    HashSet<int> cuts = [0, max];
                    while (cuts.Count <= count) cuts.Add(random.Next(1, max));
                    return cuts.Order().ToArray();
                }
            }
            failures += failed;
            Array.Sort(elapsed);
            Console.WriteLine($"vocab={vocabulary} slack={margin}% fits={trials - failed}/{trials} tiedMiss={tiedFailures} " +
                $"p50={elapsed[(trials - 1) / 2]:F3}ms p95={elapsed[(int)((trials - 1) * 0.95)]:F3}ms max={elapsed[^1]:F3}ms");
        }
        Require(failures == 0, $"Missed {failures} known feasible layouts.");
    }
}
