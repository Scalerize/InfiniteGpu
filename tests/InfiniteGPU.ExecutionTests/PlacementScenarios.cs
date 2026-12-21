using System.Diagnostics;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Backend.Features.Language.Infrastructure;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Transport;

namespace InfiniteGPU.ExecutionTests;

internal static class PlacementScenarios
{
    internal static void Verify()
    {
        var sampler = new LinkStatistics();
        sampler.Observe(600, double.NaN, 5);
        sampler.Observe(40, 4, 20);
        for (int i = 0; i < 80; i++)
        {
            sampler.Observe(120, 35, 7); // 28 ms RTT
            sampler.Observe(256000, 58, 10); // 20 ms of useful transfer
        }
        sampler.Observe(256000, 5000, 100);
        var reading = sampler.Read();
        Require(reading is { RoundTripMs: 28, MegabitsPerSecond: > 102.39 and < 102.41, Exchanges: 161 });

        var shape = new TransformerShape(30, 576, 1536, 9, 3, 64, 49152, 8192, true, false, 10000, 1e-5);
        var job = new Workload(2048, 128, Frames: 256, ReturnToEmbedding: true, SourceWeightBytes: 2);
        const long mib = 1 << 20;
        // A 128 MiB flat runtime allowance admitted a 3-process chat which exhausted a
        // 450 MiB participant. Bound both short and 4k-token cases with real model geometry.
        var chat = job with { ContextTokens = 4300, ChunkTokens = 128, Frames = 4096 };
        var leader = new LayerRange(0, 7);
        Require(PipelinePlanner.EstimateBytes(shape, chat, leader) > 450 * mib);
        var vocabulary = shape with { Vocabulary = 152064 };
        long vocabularyDelta = PipelinePlanner.EstimateBytes(vocabulary, job, leader)
            - PipelinePlanner.EstimateBytes(shape, job, leader);
        long expectedDelta = (vocabulary.EmbeddingElements - shape.EmbeddingElements) * job.WeightBytes;
        Require(vocabularyDelta >= expectedDelta && vocabularyDelta - expectedDelta < mib);
        Require(PipelinePlanner.EstimateBytes(shape, chat, new LayerRange(7, 13)) >= 438 * mib);
        var slow = new WorkerOffer("lan-only", 1600 * mib, 31e9, 500_000, 0.210);
        var a = new WorkerOffer("a", 900 * mib, 26e9, 24e6, 0.020);
        var b = new WorkerOffer("b", 900 * mib, 25e9, 24e6, 0.019);
        WorkerOffer[] offers = [slow, a, b];
        var opt = new PlacementOptions(MaximumStages: 2, EstimatedInputTokens: 700);
        var two = PipelinePlanner.Plan(shape, job, offers, 2, opt);
        Require(two.Stages.Select(p => p.Worker).ToHashSet().SetEquals(["a", "b"]));
        Require(PipelinePlanner.Plan(shape, job, offers, 0, opt).Stages.Count == 1);
        // Extremely fast CPU, minuscule uplink, same latency. Throughput determines the path here.
        var large = job with { AdapterRank = 4, ConcurrentSequences = 2, Frames = 4 };
        var trained = PipelinePlanner.Plan(shape, large, [slow with { RoundTripSeconds = 0.010 }, a, b], 2,
            opt with { EstimatedInputTokens = 65536 });
        Require(trained.Stages.All(p => p.Worker != slow.Id));
        using var routes = new RecentRoutes(Options.Create(new LanguageOptions()));
        routes.Record("a", "b", new LinkSample(double.NaN, -10, 4));
        Require(!routes.Any);
        routes.Record("a", "b", new LinkSample(850, 0.35, 10));
        Require(routes.Find("b", "a")?.RoundTripMs == 850);
        var c = new WorkerOffer("c", 900 * mib, 20e9, 21e6, 0.027);
        var measured = PipelinePlanner.Plan(shape, job, [a, b, c], 2, opt with { ObservedLink = routes.Find });
        Require(measured.Stages.Any(p => p.Worker == "c"));
        var many = Enumerable.Range(0, 96).Select(i => slow with
        {
            Id = "w" + i, RoundTripSeconds = (i + 1) * 0.002, LinkBytesPerSecond = (i + 1) * 1e6,
            ComputeBytesPerSecond = 10e9 + (i % 5) * 1e9, MemoryBytes = (500 + (96 - i)) * mib
        }).ToArray();
        var cold = PipelinePlanner.Plan(shape, job with { Frames = 2 },
            many.Select(o => o with { Cached = false }).ToArray(), 2, opt);
        Require(cold.Stages.Any(s => int.Parse(s.Worker[1..]) > 50));
        var timer = Stopwatch.StartNew();
        var best = PipelinePlanner.Plan(shape, job, many, 0, opt with { MaximumStages = 24, ObservedLink = routes.Find });
        Require(best.Stages.Count is >= 2 and <= 24);
        Require(best.Stages.Sum(s => s.Layers.Count) == shape.Layers);
        Require(best.Stages.Select(s => s.Worker).Distinct().Count() == best.Stages.Count);
        Console.WriteLine($"PASS placement on 96 offers in {timer.Elapsed.TotalMilliseconds:F2} ms, selected {best.Stages.Count} workers. Slow link and RTT avoided.");

        var id = Guid.NewGuid();
        Candidate Pair(double compute, double mbps, double latency) => new(Guid.NewGuid(), "provider", "socket",
            500 * mib, 0, 1500 * mib, 0, 1, compute, mbps, latency, id, Guid.NewGuid(), null,
            DateTime.UnixEpoch, false, 0, 2 * mib, 0, 5 * mib, 0.8m, false, 0, 1);
        var congested = Pair(10, 1.1, 150);
        var efficient = Pair(8, 100, 19);
        Require(MatchPlanner.Select([congested, efficient], 1).Single() == efficient);
        Require(MatchPlanner.Select([congested, efficient with { Ram = 1000 * mib }], 1).Single() == congested);
        var cached = congested with { CachePreference = 1 };
        Require(MatchPlanner.Select([cached, efficient], 1).Single() == cached);
        Console.WriteLine("PASS passive RTT, bulk throughput, warm cache, restrictions and dispatch ranking.");
    }
}
