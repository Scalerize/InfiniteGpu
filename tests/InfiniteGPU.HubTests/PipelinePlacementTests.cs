using System.Diagnostics;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Transport;
using Xunit;
using Xunit.Abstractions;

namespace InfiniteGPU.HubTests;

public sealed class PipelinePlacementTests(ITestOutputHelper log)
{
    private const long MiB = 1 << 20;
    private static readonly TransformerShape Smol = new(30, 576, 1536, 9, 3, 64, 49152, 8192, true, false, 10000, 1e-5);

    [Fact]
    public void DirectXReservationFitsAlongsideTheStageAndHostTransfers()
    {
        Assert.Equal(0L, ProcessBudget.ProjectionBytes(768 * MiB, 768 * MiB, 128 * MiB));
        Assert.Equal(0L, ProcessBudget.ProjectionBytes(768 * MiB, 750 * MiB, 128 * MiB));
        Assert.Equal(0L, ProcessBudget.ProjectionBytes(768 * MiB, -1, 128 * MiB));
        Assert.Equal(0L, ProcessBudget.ProjectionBytes(768 * MiB, 128 * MiB, -1));
        Assert.Equal(128 * MiB, ProcessBudget.ProjectionBytes(768 * MiB, 440 * MiB, 128 * MiB));
        Assert.Equal(1536 * MiB, ProcessBudget.ProjectionBytes(30720 * MiB, 26500 * MiB, 1536 * MiB));
        var stage = PipelinePlanner.EstimateBytes(Smol, new Workload(128, 128, Frames: 3,
            ReturnToEmbedding: true, SourceWeightBytes: 2), new LayerRange(0, 28));
        long budget = ProcessBudget.ProjectionBytes(768 * MiB, stage, 128 * MiB);
        Assert.InRange(budget, 1 * MiB, 32 * MiB);
        Assert.True(2 * budget + stage + 24 * MiB <= 768 * MiB);
    }

    [Fact]
    public void DuplicateCachedPrefixesDoNotDisplaceTheOnlyWarmMiddleAndTail()
    {
        var job = new Workload(128, 128, Frames: 3, ReturnToEmbedding: true, SourceWeightBytes: 2);
        WorkerOffer Offer(string name, int start, int count) =>
            new(name, 512 * MiB, 10e9, 10e6, 0.02, Cached: false, new LayerRange(start, count));
        WorkerOffer[] offers = [
            Offer("a", 0, 10), Offer("b", 0, 10), Offer("c", 0, 10), Offer("d", 0, 10),
            Offer("middle", 10, 9), Offer("tail", 19, 11)
        ];
        var reference = PipelinePlanner.Plan(Smol, job, [offers[0], offers[4], offers[5]], 3);
        foreach (var pool in new[] { offers, offers.Reverse().ToArray() })
        {
            var actual = PipelinePlanner.Plan(Smol, job, pool, 3);
            Assert.Equal(reference.ProjectedSeconds, actual.ProjectedSeconds, 7);
            Assert.Equal([10, 9, 11], actual.Stages.Select(s => s.Layers.Count).ToArray());
            Assert.Equal("middle", actual.Stages[1].Worker);
            Assert.Equal("tail", actual.Stages[2].Worker);
        }
    }

    [Fact]
    public void HeterogeneousNetworksAgreeWithExhaustiveFeasibility()
    {
        const int networks = 480;
        var random = new Random(0x413b);
        int feasible = 0, rejected = 0;
        for (int trial = 0; trial < networks; trial++)
        {
            var model = Smol with
            {
                Layers = random.Next(2, 9), Tied = random.Next(2) == 1, AttentionBias = trial % 2 == 0,
                Vocabulary = random.Next(1024, 40000), KeyValueHeads = trial % 2 == 0 ? 1 : 3
            };
            var job = new Workload(random.Next(256, 4097), random.Next(16, 129), random.Next(1, 4),
                AdapterRank: trial % 4 == 0 ? 8 : 0, WeightBytes: trial % 5 == 0 ? 2 : 4, Frames: trial % 16 + 1,
                ReturnToEmbedding: model.Tied && trial % 3 != 0, SourceWeightBytes: 2,
                LeaderScratchBytes: trial % 4 == 0 ? random.Next(1, 12) * MiB : 0);
            var offers = Enumerable.Range(0, random.Next(2, 7)).Select(i =>
            {
                var estimate = new LayerRange(0, random.Next(1, model.Layers + 1));
                var cached = random.Next(0, model.Layers);
                return new WorkerOffer("node-" + i, Math.Max(1L,
                    PipelinePlanner.EstimateBytes(model, job, estimate) + random.Next(-68, 5) * MiB),
                    random.Next(3, 31) * 1e9, random.Next(1, 50) * 1e6, random.Next(1, 200) / 1000.0, false,
                    trial % 3 == 0 ? new LayerRange(cached, random.Next(1, model.Layers - cached + 1)) : null,
                    Math.Max(1L, PipelinePlanner.DiskBytes(model, job, estimate) + random.Next(-23, 18) * MiB));
            }).ToArray();
            int maxStages = random.Next(1, Math.Min(model.Layers, offers.Length) + 1);
            bool any = false;
            for (int devices = 1; devices <= maxStages; devices++)
            {
                bool possible = Fits(0, devices, 0);
                if (possible) feasible++; else rejected++;
                any |= possible;
                Check(devices, possible);
            }
            Check(0, any);

            void Check(int requested, bool possible)
            {
                PipelinePlacement? answer = null;
                try { answer = PipelinePlanner.Plan(model, job, offers, requested, new PlacementOptions(maxStages)); }
                catch (InvalidOperationException) when (!possible) { }
                Assert.True((answer != null) == possible, $"Network {trial} with {requested} stages has feasibility {possible}");
                if (answer == null) return;
                Assert.InRange(answer.Stages.Count, 1, maxStages);
                if (requested > 0) Assert.Equal(requested, answer.Stages.Count);
                Assert.True(double.IsFinite(answer.ProjectedSeconds) && answer.ProjectedSeconds > 0);
                int next = 0;
                var known = new HashSet<string>();
                foreach (var stage in answer.Stages)
                {
                    Assert.True(known.Add(stage.Worker));
                    var worker = offers.Single(o => o.Id == stage.Worker);
                    Assert.Equal(next, stage.Layers.Start);
                    Assert.Equal(PipelinePlanner.EstimateBytes(model, job, stage.Layers), stage.PeakBytes);
                    Assert.InRange(stage.PeakBytes, 1, worker.MemoryBytes);
                    Assert.InRange(PipelinePlanner.DiskBytes(model, job, stage.Layers), 1, worker.CacheLimitBytes);
                    next += stage.Layers.Count;
                }
                Assert.Equal(model.Layers, next);
            }

            // Independent enumeration of all worker permutations and contiguous layer cuts.
            bool Fits(int cursor, int remaining, int used)
            {
                for (int count = remaining == 1 ? model.Layers - cursor : 1;
                     count <= model.Layers - cursor - remaining + 1; count++)
                {
                    var range = new LayerRange(cursor, count);
                    long memory = PipelinePlanner.EstimateBytes(model, job, range);
                    long disk = PipelinePlanner.DiskBytes(model, job, range);
                    for (int i = 0; i < offers.Length; i++)
                    {
                        if ((used & (1 << i)) != 0 || offers[i].MemoryBytes < memory || offers[i].CacheLimitBytes < disk)
                            continue;
                        if (remaining == 1 || Fits(cursor + count, remaining - 1, used | (1 << i))) return true;
                    }
                }
                return false;
            }
        }
        Assert.True(feasible > 200 && rejected > 200);
        log.WriteLine($"ORACLE {networks} networks + {feasible} feasible + {rejected} rejected.");
    }

    [Fact]
    public void ProfileCandidatePool()
    {
        var job = new Workload(2048, 128, Frames: 256, ReturnToEmbedding: true, SourceWeightBytes: 2);
        var candidates = Enumerable.Range(0, 96).Select(i => new WorkerOffer($"n{i}", (500 + (96 - i)) * MiB,
            10e9 + (i % 5) * 1e9, (i + 1) * 1e6, (i + 1) * .002, Cached: i % 4 == 0)).ToArray();
        int calls = 0;
        LinkSample? Observe(string lead, string other)
        {
            calls++;
            return lead == "n1" && other == "n2" ? new(2, 1000, 50) : null;
        }
        var options = new PlacementOptions(24, 700, ObservedLink: Observe);
        var times = new double[21];
        var bytes = new long[times.Length];
        for (int i = -3; i < times.Length; i++)
        {
            calls = 0;
            long baseline = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            var plan = PipelinePlanner.Plan(Smol, job, candidates, 0, options);
            if (i < 0) continue;
            times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            bytes[i] = GC.GetAllocatedBytesForCurrentThread() - baseline;
            Assert.InRange(plan.Stages.Count, 2, 24);
        }
        Array.Sort(times);
        Array.Sort(bytes);
        log.WriteLine($"PROFILE 96 offers 1..24 stages: p50 {times[10]:F3} ms p95 {times[19]:F3} ms, median {bytes[10]} B, routes {calls}.");
    }
}
