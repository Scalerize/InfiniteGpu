using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Transport;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class PlacementOptimalityTests
{
    private const long MiB = 1 << 20;
    private static readonly TransformerShape Shape = new(7, 256, 768, 4, 2, 64, 4096, 4096,
        true, false, 1_000_000, 1e-6, QueryKeyNorm: true);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void EqualTimeAndPeakPreserveWarmTailRegardlessOfOfferOrder(bool phases, bool reverse)
    {
        var shape = Shape with { Layers = 2 };
        var job = new Workload(64, 16, ReturnToEmbedding: true, SourceWeightBytes: 2, Frames: 3)
            { StreamWeights = phases, PhaseWeights = phases };
        long capacity = phases ? PipelinePlanner.DiskBytes(shape, job, new(0, 1)) : 64 * MiB;
        var warm = new WorkerOffer("tail", 512 * MiB, 10e9, 100e6, .001, Cached: false,
            CachedRange: new(1, 1), CacheLimitBytes: capacity);
        var cold = warm with { Id = "start", CachedRange = null };
        // The leading embedding masks the shorter simultaneous download in either order.
        // Both views have exactly the same execution and maximum download time.
        var plan = PipelinePlanner.Plan(shape, job, reverse ? [cold, warm] : [warm, cold], 2);
        Assert.Equal("tail", plan.Stages[1].Worker);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public void OneTraversalMatchesTheBestLatencyAcrossEveryOrderAndCut(bool compressed, bool training, bool recurrent)
    {
        var random = new Random(41);
        var shape = recurrent ? Shape with { Delta = new("rrraraa", 2, 4, 64, 3, 32) } : Shape;
        if (compressed)
        {
            var codes = WeightLayout.ForStage(shape, new(0, shape.Layers), false)
                .Select(s => (byte)(s.Dimensions.Length < 2 || s.Name.Contains(".conv1d.") || s.Name.Contains(".layers.4.") ? GgmlType.F32 :
                    s.Name.Contains(".layers.3.") ? GgmlType.Q8_0 : GgmlType.Q4_K)).ToArray();
            shape = shape with { Storage = new(codes, false) };
        }
        for (int i = 0; i < 96; i++)
        {
            int machines = random.Next(2, 6);
            int requested = random.Next(0, machines + 1);
            int sequences = random.Next(1, 5);
            var job = new Workload(64, 16, sequences, training ? 4 : 0, ReturnToEmbedding: i % 2 == 0,
                SourceWeightBytes: 2, Frames: random.Next(1, 32)).WithTokenizer(65536, 8);
            var offers = Enumerable.Range(0, machines).Select(n =>
            {
                int from = random.Next(0, shape.Layers);
                var part = new LayerRange(from, random.Next(1, shape.Layers - from + 1));
                return new WorkerOffer(n.ToString(), random.Next(240, 512) * MiB,
                    1e9 * random.Next(1, 50), 1e6 * random.Next(1, 1000), .00025 * random.Next(1, 30),
                    Cached: random.Next(4) == 0, CachedRange: i % 3 == 0 ? null : part);
            }).ToArray();
            var routing = new PlacementOptions(EstimatedInputTokens: random.Next(1, 65), InferenceSequences: sequences,
                ObservedLink: (a, b) => new LinkSample(3 + 2 * a[0] - b[0], 1024, 8));
            var actual = PipelinePlanner.Plan(shape, job, offers, requested, routing);
            double best = Minimum(shape, job, offers, requested, routing);
            Assert.InRange(Math.Abs(actual.ProjectedSeconds - best), 0, 1e-11 * Math.Max(1, best));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void TwoWorkerSlopeChangesMatchExhaustiveScoring(bool compressed, bool train)
    {
        var random = new Random(47037);
        var shape = Shape with { Layers = 59 };
        if (compressed)
        {
            var codes = WeightLayout.ForStage(shape, new(0, shape.Layers), false)
                .Select(s => (byte)(s.Dimensions.Length < 2 ? GgmlType.F32 :
                    s.Name.Contains(".layers.18.") || s.Name.Contains(".layers.41.") ? GgmlType.Q8_0 : GgmlType.Q4_K)).ToArray();
            shape = shape with { Storage = new(codes, false) };
        }
        for (int i = 0; i < 80; i++)
        {
            int sequences = random.Next(1, 5);
            var job = new Workload(64, 32, sequences, train ? 4 : 0, ReturnToEmbedding: i % 2 == 0,
                SourceWeightBytes: 2, Frames: i % 3 == 0 ? 1 : random.Next(2, 128)).WithTokenizer(128000, 6);
            var offers = Enumerable.Range(0, 3).Select(n =>
            {
                int from = random.Next(0, shape.Layers);
                var part = new LayerRange(from, random.Next(1, shape.Layers - from + 1));
                return new WorkerOffer(n.ToString(), (n < 2 ? 520 : random.Next(250, 600)) * MiB,
                    1e9 * random.Next(1, 60), 1e6 * random.Next(1, 400), random.Next(1, 60) * .001,
                    Cached: random.Next(5) == 0, CachedRange: random.Next(3) == 0 ? null : part);
            }).ToArray();
            // The budget fits the critical points, far fewer than the 348 possible cut/order pairs.
            var options = new PlacementOptions(InferenceSequences: sequences, EstimatedInputTokens: random.Next(1, 65),
                SearchSteps: 90);
            var selected = PipelinePlanner.Plan(shape, job, offers, 2, options);
            double best = Minimum(shape, job, offers, 2, options);
            Assert.InRange(Math.Abs(selected.ProjectedSeconds - best), 0, 1e-11 * Math.Max(1, best));
        }
    }

    [Fact]
    public void EquivalentPcsStayDistinctAndDoNotMaskAPairSpecificDelay()
    {
        var device = new WorkerOffer("a", 512 * MiB, 8e9, 10e6, .003);
        var workers = new[] { device, device with { Id = "b" }, device with { Id = "c" } };
        var job = new Workload(64, 32, 2, Frames: 10, ReturnToEmbedding: true);
        var plan = PipelinePlanner.Plan(Shape, job, workers, 3);
        Assert.Equal(3, plan.Stages.DistinctBy(s => s.Worker).Count());
        var calls = new HashSet<(string, string)>();
        var next = PipelinePlanner.Plan(Shape, job, workers, 2, new(ObservedLink: (a, b) =>
        {
            Assert.True(calls.Add((a, b)));
            return new LinkSample(a == "c" && b == "b" ? 1 : 300, 1000, 12);
        }));
        Assert.Equal(["c", "b"], next.Stages.Select(s => s.Worker));
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(2, true)]
    public void AdaptiveReplayMatchesAllOrdersCutsAndRetainedSuffixes(int stages, bool fallback)
    {
        var random = new Random(42174 + stages);
        var shape = Shape with { Layers = 13 };
        int reduced = 0, relaxed = 0;
        for (int i = 0; i < 32; i++)
        {
            var job = new Workload(256, 128, AdapterRank: 4, SourceWeightBytes: 2,
                ReturnToEmbedding: i % 2 == 0, Frames: random.Next(1, 16))
            {
                StreamWeights = true, CheckpointActivations = true
            };
            var offers = Enumerable.Range(0, fallback ? 2 : 3).Select(n =>
            {
                int from = random.Next(0, shape.Layers);
                var part = new LayerRange(from, random.Next(1, shape.Layers - from + 1));
                return new WorkerOffer(n.ToString(), (n == 0 ? random.Next(224, 242) : random.Next(213, 224)) * MiB,
                    1e9 * random.Next(1, 60), 1e6 * random.Next(1, 400), random.Next(1, 60) * .001,
                    Cached: random.Next(4) == 0, CachedRange: random.Next(3) == 0 ? null : part);
            }).ToArray();
            var options = new PlacementOptions(EstimatedInputTokens: random.Next(1, 257));
            if (fallback) options = options with { SearchSteps = 0 };
            var selected = PipelinePlanner.Fit(shape, job, offers, stages, options, false, default);
            double best = Minimum(shape, job, offers, stages, options);
            if (!double.IsFinite(best))
            {
                Assert.Null(selected.Placement);
                continue;
            }
            Assert.NotNull(selected.Placement);
            Assert.InRange(Math.Abs(selected.Placement.ProjectedSeconds - best), 0, 1e-11 * Math.Max(1, best));
            foreach (var stage in selected.Placement.Stages)
            {
                int group = PipelinePlanner.CheckpointLayers(shape, selected.Workload, stage.Layers);
                if (group < stage.Layers.Count) reduced++;
                if (group > PipelinePlanner.CheckpointLayers(shape, job, stage.Layers)) relaxed++;
                Assert.Equal(stage.PeakBytes, PipelinePlanner.EstimateBytes(shape, selected.Workload, stage.Layers));
                Assert.True(stage.PeakBytes <= offers.Single(x => x.Id == stage.Worker).MemoryBytes);
            }
        }
        Assert.True(reduced > 0 && relaxed > 0);
    }

    // Exhaustive enumeration is deliberately independent of the planner and only used on tiny fleets.
    [Theory]
    [InlineData(32)]
    [InlineData(64)]
    [InlineData(96)]
    public void ReusedSourceProjectionsPreserveTheOptimalCut(int headWidth)
    {
        var random = new Random(2205);
        var encoder = new CrossAttentionGeometry("model.", "shared.weight", "shared.weight", 24, 2, 1,
            false, true, false, true, "", false)
        {
            VariableRows = true, Relative = new(32, 128, true, false, true, 4)
        };
        var shape = Shape with
        {
            CrossAttention = encoder, HeadWidth = headWidth, QueryKeyNorm = false, KeyValueHeads = Shape.Heads
        };
        for (int i = 0; i < 80; i++)
        {
            int sequences = random.Next(1, 5);
            int requested = random.Next(2, 5);
            int window = i % 4 == 0 ? 4 : 32;
            var job = new Workload(64, window, sequences, Frames: i % 4 == 0 ? 2 : 32,
                ReturnToEmbedding: true, SourceWeightBytes: 4);
            var offers = Enumerable.Range(0, 4).Select(n => new WorkerOffer(n.ToString(), 512 * MiB,
                1e9 * random.Next(2, 30), 1e6 * random.Next(500, 3000), .00001 * random.Next(1, 25),
                Cached: true)).ToArray();
            var routing = new PlacementOptions(EstimatedInputTokens: 1, InferenceSequences: sequences);
            var actual = PipelinePlanner.Plan(shape, job, offers, requested, routing);
            double best = Minimum(shape, job, offers, requested, routing);
            Assert.InRange(Math.Abs(actual.ProjectedSeconds - best), 0, 1e-11 * Math.Max(1, best));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public void TightStorageCanMakeAWideSearchSmall(int requested)
    {
        var shape = Shape with { Layers = 36, Vocabulary = 1024 };
        var job = new Workload(64, 16, 3, SourceWeightBytes: 2, Frames: 9);
        // With storage for ten interior blocks each, most of the nominal cuts
        // would leave more than the remaining machines could possibly store.
        long disk = PipelinePlanner.DiskBytes(shape, job, new(1, 10));
        var options = new PlacementOptions(EstimatedInputTokens: 44, InferenceSequences: 3, SearchSteps: 4096);
        var random = new Random(37);
        for (int i = 0; i < 4; i++)
        {
            var offers = Enumerable.Range(0, 4).Select(n => new WorkerOffer(n.ToString(), 512 * MiB,
                1e9 * random.Next(1, 50), 1e6 * random.Next(1, 1000), .00025 * random.Next(1, 30),
                Cached: false, CachedRange: new(random.Next(0, 27), 9), CacheLimitBytes: disk)).ToArray();
            double best = Minimum(shape, job, offers, requested, options);
            Assert.True(double.IsFinite(best));
            var actual = PipelinePlanner.Plan(shape, job, offers, requested, options);
            Assert.InRange(Math.Abs(actual.ProjectedSeconds - best), 0, 1e-11 * Math.Max(1, best));
        }
    }

    private static double Minimum(TransformerShape shape, Workload job, WorkerOffer[] offers, int requested,
        PlacementOptions options)
    {
        // Count logical weights independently of the physical quantized storage and prefix tables.
        var logical = WeightLayout.Enumerate(shape, new(0, shape.Layers), false).ToArray();
        long[] elementsPerLayer = Enumerable.Range(0, shape.Layers)
            .Select(i => logical.Where(t => t.Name.StartsWith($"{shape.LayerPrefix}{i}.", StringComparison.Ordinal))
                .Sum(t => t.Elements)).ToArray();
        double best = double.PositiveInfinity;
        long frames = options.Frames(job, shape);
        var source = SourceTransfer.For(shape.CrossAttention, job.ChunkTokens, options.InferenceSequences);
        int parallel = job.Training ? job.ConcurrentSequences :
            Math.Min(options.InferenceSequences, job.ConcurrentSequences);
        Visit(0, 0, -1, 0, 0, 0, 0);
        return best;

        void Visit(int start, int depth, int leader, int used, double startup, double sum, double slowest)
        {
            for (int i = 0; i < offers.Length; i++)
            {
                if ((used & (1 << i)) != 0) continue;
                var pc = offers[i];
                for (int end = start + 1; end <= shape.Layers; end++)
                {
                    bool last = end == shape.Layers;
                    if (requested != 0 && (last ? depth + 1 != requested : depth + 1 >= requested)) continue;
                    LayerRange part = new(start, end - start);
                    if (PipelinePlanner.EstimateBytes(shape, job, part) > pc.MemoryBytes ||
                        PipelinePlanner.DiskBytes(shape, job, part) > pc.CacheLimitBytes) continue;
                    long bytes = PipelinePlanner.StoredBytes(shape, job, part);
                    if (pc.CachedRange is { } cached)
                    {
                        int a = Math.Max(cached.Start, start);
                        int b = Math.Min(cached.End, end);
                        if (a < b) bytes -= PipelinePlanner.StoredBytes(shape, job, new(a, b - a));
                    }
                    if (start == 0 && pc.CachedRange?.Start != 0) bytes += job.LeaderTokenizerFileBytes;
                    double cold = pc.Cached ? 0 : options.BandwidthWeight * bytes / pc.LinkBytesPerSecond;
                    double transfer = leader < 0 ? 0 : options.WireSeconds(offers[leader], pc, shape, job, last, frames);
                    bool projection = job.ReturnToEmbedding ? start == 0 : last;
                    long elements = projection ? shape.EmbeddingElements : 0;
                    for (int layer = start; layer < end; layer++) elements += elementsPerLayer[layer];
                    double s = elements * job.WeightBytes * (job.Training ? 3d : 1d) / pc.ComputeBytesPerSecond + transfer;
                    if (shape.CrossAttention != null)
                    {
                        // Each encoder key and value matrix is used by the source chunks only.
                        long shared = 2L * shape.Width * shape.KeyValueWidth * (end - start);
                        s = ((elements - shared) + shared * (double)source.Calls / frames)
                            * job.WeightBytes / pc.ComputeBytesPerSecond + transfer;
                    }
                    if (job.CheckpointActivations)
                    {
                        // Enumerate all locally valid suffixes, including a full graph.
                        // Positive compute costs make the largest feasible suffix optimal.
                        for (int cut = start; cut < end; cut++)
                        {
                            string mask = new string('r', cut) + new string('k', shape.Layers - cut);
                            var candidate = job with { CheckpointPattern = mask };
                            if (PipelinePlanner.EstimateBytes(shape, candidate, part) <= pc.MemoryBytes) break;
                            s += elementsPerLayer[cut] * job.WeightBytes / pc.ComputeBytesPerSecond;
                        }
                    }
                    double maxCold = Math.Max(startup, cold), maxStage = Math.Max(slowest, s);
                    if (last)
                    {
                        double total = maxCold + sum + s + (frames - 1) * Math.Max(maxStage, (sum + s) / parallel);
                        best = Math.Min(best, total);
                    }
                    else Visit(end, depth + 1, leader < 0 ? i : leader, used | (1 << i), maxCold, sum + s, maxStage);
                }
            }
        }
    }
}
