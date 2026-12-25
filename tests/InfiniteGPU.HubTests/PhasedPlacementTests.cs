using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class PhasedPlacementTests
{
    private static readonly DecoderConfig Config = new()
    {
        ModelType = "llama", NumHiddenLayers = 12, HiddenSize = 256, IntermediateSize = 768,
        NumAttentionHeads = 4, NumKeyValueHeads = 2, MaxPositionEmbeddings = 4096,
        VocabSize = 4096, TieWordEmbeddings = true, TorchDtype = "bfloat16"
    };

    private static readonly Workload Request = new Workload(512, 96, 2, Frames: 17,
        SourceWeightBytes: 2, ReturnToEmbedding: true, MatrixWorkspaceBytes: 1 << 20).WithTokenizer(57301, 4);
    private static readonly PlacementOptions Hub = new(EstimatedInputTokens: 192, InferenceSequences: 2)
        { AllowWeightPhases = true };

    private static WorkerOffer Computer(string id, long bytes) =>
        new(id, 768L << 20, 1e10, 4e6, 0.006, false, CacheLimitBytes: bytes);

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void PredictedReloadIsTheExactSumOfNonresidentMatrices(bool tied, bool returnToEmbedding)
    {
        var config = Config with { TieWordEmbeddings = tied };
        var shape = config.Shape;
        var job = Request with { ReturnToEmbedding = returnToEmbedding, StreamWeights = true,
            PhaseWeights = true, MatrixWorkspaceBytes = 0 };
        var random = new Random(792);
        int checks = 0;
        for (int first = 0; first < shape.Layers; first++)
        for (int end = first + 1; end <= shape.Layers; end++)
        {
            var layers = new LayerRange(first, end - first);
            long total = PipelinePlanner.StoredBytes(shape, job, layers);
            var cost = WeightPhasePlan.Measure(shape, job, layers);
            var stage = new StageDefinition(config, job, layers);
            Assert.Throws<IOException>(() => new WeightPhasePlan(stage, cost.MinimumBytes - 1));
            foreach (long limit in new[] { cost.MinimumBytes, total, total - 1,
                         random.NextInt64(cost.MinimumBytes, total), random.NextInt64(cost.MinimumBytes, total) })
            {
                var layout = new WeightPhasePlan(stage, limit);
                long deferred = WeightPhasePlan.ReloadBytes(shape, job, layers, limit);
                Assert.Equal(total - layout.FixedBytes, deferred);
                Assert.Equal(layout.Groups.Sum(g => g.Sum(t => t.StorageBytes(config.SourceWeightBytes))), deferred);
                Assert.InRange(layout.FixedBytes + layout.LargestBytes, cost.MinimumBytes, limit);
                Assert.Equal(limit == total, layout.Groups.Length == 0);
                checks++;
            }
        }
        Assert.Equal(390, checks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyCapableHostsCanReloadAndNeverBelowOneGroup(bool train)
    {
        var shape = Config.Shape;
        var all = new LayerRange(0, shape.Layers);
        var work = Request with { AdapterRank = train ? 4 : 0, TrainingOnly = train, LeaderScratchBytes = train ? 39533 : 0 };
        var phased = work with { PhaseWeights = true, StreamWeights = true, MatrixWorkspaceBytes = 0 };
        long minimum = PipelinePlanner.DiskBytes(shape, phased, all);
        long total = PipelinePlanner.DiskBytes(shape, work, all);
        Assert.True(total > 2 * minimum);

        PlacementAttempt Try(long bytes, bool enabled = true) => PipelinePlanner.Fit(shape, work, [Computer("pc", bytes)],
            0, Hub with { AllowWeightPhases = enabled }, false, default);
        Assert.Null(Try(minimum - 1).Placement);
        Assert.Null(Try(minimum, false).Placement);
        var fit = Try(minimum);
        Assert.Equal(all, Assert.Single(fit.Placement!.Stages).Layers);
        Assert.True(fit.Workload.PhaseWeights && fit.Workload.StreamWeights);
        Assert.Null(fit.Workload.ResidentProjections);
        Assert.Equal(0, fit.Workload.MatrixWorkspaceBytes);
        Assert.Equal((work.ContextTokens, work.ChunkTokens, work.ConcurrentSequences, work.AdapterRank, work.TrainingOnly),
            (fit.Workload.ContextTokens, fit.Workload.ChunkTokens, fit.Workload.ConcurrentSequences,
                fit.Workload.AdapterRank, fit.Workload.TrainingOnly));
        Assert.False(Try(total).Workload.PhaseWeights);
        Assert.True(fit.Placement.ProjectedSeconds > Try(total - 1).Placement!.ProjectedSeconds);
        Assert.Equal(total, PipelinePlanner.ReserveDisk(shape, fit.Workload, all, long.MaxValue));
        Assert.Equal(minimum + 10, PipelinePlanner.ReserveDisk(shape, fit.Workload, all, minimum + 10));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RowIntervalsAreUsedOnlyBelowTheMinimumForWholeMatrices(bool train)
    {
        var shape = Config.Shape;
        var all = new LayerRange(0, shape.Layers);
        var work = Request with { AdapterRank = train ? 4 : 0, TrainingOnly = train };
        var grouped = work with { PhaseWeights = true, StreamWeights = true, MatrixWorkspaceBytes = 0 };
        var rows = grouped with { SliceWeightRows = true };
        long full = PipelinePlanner.DiskBytes(shape, work, all);
        long groups = PipelinePlanner.DiskBytes(shape, grouped, all);
        long minimum = PipelinePlanner.DiskBytes(shape, rows, all);
        Assert.True(minimum < groups && groups < full);

        PlacementAttempt Try(long bytes, bool allowRows = true, bool allowPhases = true) =>
            PipelinePlanner.Fit(shape, work, [Computer("pc", bytes)], 0,
                Hub with { AllowWeightPhases = allowPhases, AllowWeightRows = allowRows }, false, default);
        Assert.Null(Try(minimum - 1).Placement);
        Assert.Null(Try(minimum, false).Placement);
        Assert.Null(Try(minimum, true, false).Placement);
        Assert.False(Try(groups).Workload.SliceWeightRows);
        Assert.False(Try(full).Workload.PhaseWeights);
        foreach (long limit in new[] { minimum, minimum + 1049, groups - 1 })
        {
            var fit = Try(limit);
            Assert.Equal(all, Assert.Single(fit.Placement!.Stages).Layers);
            Assert.True(fit.Workload.PhaseWeights && fit.Workload.StreamWeights && fit.Workload.SliceWeightRows);
            Assert.Equal(work.AdapterRank, fit.Workload.AdapterRank);
            Assert.Equal(limit, PipelinePlanner.ReserveDisk(shape, fit.Workload, all, limit));
            long stored = PipelinePlanner.StoredBytes(shape, fit.Workload, all);
            long capacity = limit - (full - stored);
            var plan = new WeightPhasePlan(new(Config, fit.Workload, all), capacity);
            Assert.NotEmpty(plan.Intervals);
            Assert.Equal(stored - plan.FixedBytes,
                WeightPhasePlan.ReloadBytes(shape, fit.Workload, all, capacity));
            Assert.Equal(plan.Groups.Length + plan.Intervals.Sum(i => i.Count), plan.Count);
            var traffic = WeightPhasePlan.Reload(shape, fit.Workload, all, capacity);
            long intervals = plan.Intervals.Sum(i => (long)i.Count);
            Assert.Equal(plan.Intervals.Sum(i => i.Rows * i.Stride), traffic.FragmentBytes);
            Assert.InRange(traffic.MinimumRequests, intervals, plan.Count);
        }
    }

    [Fact]
    public void FullArchivesOnTwoWorkersWinOverReloadingOnOne()
    {
        var shape = Config.Shape;
        var first = new LayerRange(0, 3);
        var rest = new LayerRange(3, shape.Layers - 3);
        long disk1 = PipelinePlanner.DiskBytes(shape, Request, first);
        long disk2 = PipelinePlanner.DiskBytes(shape, Request, rest);
        var workers = new[] { Computer("one", disk1), Computer("two", disk2) };
        var fit = PipelinePlanner.Fit(shape, Request, workers, 0, Hub, false, default);
        Assert.False(fit.Workload.PhaseWeights);
        Assert.Equal(2, fit.Placement!.Stages.Count);
        Assert.NotNull(PipelinePlanner.Fit(shape, Request, workers, 1, Hub, false, default).Placement);
        var constrained = workers.Select(pc => pc with { CacheLimitBytes = pc.CacheLimitBytes / 2 }).ToArray();
        var reload = PipelinePlanner.Fit(shape, Request, constrained, 2, Hub, false, default);
        Assert.True(reload.Workload.PhaseWeights);
        Assert.Equal(2, reload.Placement!.Stages.Count);
        foreach (var placement in reload.Placement.Stages)
        {
            var pc = constrained.Single(w => w.Id == placement.Worker);
            Assert.True(PipelinePlanner.DiskBytes(shape, reload.Workload, placement.Layers) <= pc.CacheLimitBytes);
        }
    }

    [Fact]
    public void EveryFeasibleBoundaryAndOrderAgreeWithTheCostOfActualGroupReplacement()
    {
        var shape = Config.Shape;
        var rnd = new Random(904);
        var work = Request with { StreamWeights = true, MatrixWorkspaceBytes = 0, PhaseWeights = true };
        for (int test = 0; test < 80; test++)
        {
            var offers = new[] { Computer("left", rnd.Next(2200000, 10000000)),
                Computer("right", rnd.Next(2200000, 10000000)) with { LinkBytesPerSecond = rnd.Next(1, 21) * 1e6 } };
            var plan = PipelinePlanner.Fit(shape, Request, offers, 2, Hub, false, default);
            Assert.True(plan.Workload.PhaseWeights);
            var expected = double.PositiveInfinity;
            foreach (var lead in new[] { 0, 1 })
            for (int cut = 1; cut < shape.Layers; cut++)
            {
                var a = offers[lead];
                var b = offers[1 - lead];
                var first = new LayerRange(0, cut);
                var last = new LayerRange(cut, shape.Layers - cut);
                if (PipelinePlanner.DiskBytes(shape, work, first) > a.CacheLimitBytes ||
                    PipelinePlanner.DiskBytes(shape, work, last) > b.CacheLimitBytes) continue;
                long frames = Hub.Frames(work);
                var left = Measure(a, first);
                var right = Measure(b, last);
                double wire = Hub.WireSeconds(a, b, shape, work, true, frames);
                double chain = left.Seconds + right.Seconds + wire;
                double total = Math.Max(left.Startup, right.Startup) + chain +
                    (frames - 1) * Math.Max(left.Seconds, right.Seconds + wire);
                expected = Math.Min(expected, total);

                (double Startup, double Seconds) Measure(WorkerOffer pc, LayerRange layers)
                {
                    bool leader = layers.Start == 0;
                    long extra = leader ? work.LeaderTokenizerFileBytes : 0;
                    var actual = new WeightPhasePlan(new(Config, work, layers), pc.CacheLimitBytes - extra);
                    long bytes = PipelinePlanner.StoredBytes(shape, work, layers);
                    double rate = Hub.BandwidthWeight / pc.LinkBytesPerSecond;
                    double seconds = (shape.LayerElements(layers) + (leader ? shape.EmbeddingElements : 0)) *
                        (work.WeightBytes / pc.ComputeBytesPerSecond);
                    long room = pc.CacheLimitBytes - extra - actual.FixedBytes;
                    long reload = bytes - actual.FixedBytes;
                    long requests = reload == 0 ? 0 : (reload + room - 1) / room;
                    seconds += reload * rate * (1 - 1d / frames) +
                        requests * Hub.LatencyWeight * pc.RoundTripSeconds;
                    return ((bytes + extra) * rate, seconds);
                }
            }
            Assert.Equal(expected, plan.Placement!.ProjectedSeconds, 8);
        }
    }
}
