using InfiniteGPU.Compute.Planning;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class AttentionPlacementTests
{
    private static readonly TransformerShape Shape = new(12, 512, 1024, 8, 2, 64, 4096,
        131072, false, false, 1_000_000, 1e-6);
    private static readonly Workload Job = new(65536, 64, ConcurrentSequences: 2, Frames: 4, SourceWeightBytes: 2);
    private static WorkerOffer Worker(string name, long memoryMiB, long disk = long.MaxValue) =>
        new(name, memoryMiB << 20, 10e9, 1e9, 0, CacheLimitBytes: disk);

    [Fact]
    public void FallbackOnlyWhenShrinkingPrefillOrStreamingWeightsCannotKeepTheHistory()
    {
        long weights = PipelinePlanner.ModelBytes(Shape, 2);
        var all = new LayerRange(0, Shape.Layers);
        long cache = 2L * Shape.KeyValueWidth * Shape.Layers * Job.ContextTokens * Job.WeightBytes;
        Assert.Equal(0, PipelinePlanner.AttentionFileBytes(Shape, Job, all));
        var ample = PipelinePlanner.Fit(Shape, Job, [Worker("a", 2200)], 1, new(), false, default);
        Assert.NotNull(ample.Placement);
        Assert.Equal(0, ample.Workload.AttentionPageTokens);
        var resident = PipelinePlanner.Fit(Shape, Job, [Worker("a", 544)], 1, new(), false, default);
        Assert.NotNull(resident.Placement);
        Assert.False(resident.Workload.StreamWeights);
        Assert.True(resident.Workload.AttentionPageTokens > 0);
        Assert.Equal(Job.ConcurrentSequences, resident.Workload.ConcurrentSequences);
        Assert.Equal(Job.ContextTokens, resident.Workload.ContextTokens);
        Assert.Equal(weights + 2 * cache, PipelinePlanner.DiskBytes(Shape, resident.Workload, all));

        // Weights fit, the KV state is too large for RAM, and the disk is short by one byte.
        var insufficient = Worker("a", 252, weights + cache - 1);
        Assert.Null(PipelinePlanner.Fit(Shape, Job, [insufficient], 1, new(), false, default).Placement);
        var exact = Worker("a", 252, weights + cache);
        var fit = PipelinePlanner.Fit(Shape, Job, [exact], 1, new(), false, default);
        Assert.True(fit.Workload.StreamWeights);
        Assert.Equal(1, fit.Workload.ConcurrentSequences);
        Assert.Equal(cache, PipelinePlanner.AttentionFileBytes(Shape, fit.Workload, all));
        Assert.True(Assert.Single(fit.Placement!.Stages).PeakBytes <= exact.MemoryBytes);
    }

    [Fact]
    public void HeterogeneousHistoryIsPrivateToEachStageAndIndependentOfItsWeightCache()
    {
        var shape = Shape with { SlidingWindow = 512, WindowPattern = "ssfsfsfffsfs" };
        var job = Job with { AttentionPageTokens = 128, ConcurrentSequences = 3 };
        var plan = PipelinePlanner.Plan(shape, job, [Worker("a", 448), Worker("b", 336)], 2);
        long total = 0;
        foreach (var s in plan.Stages)
        {
            long rows = Enumerable.Range(s.Layers.Start, s.Layers.Count)
                .Sum(i => shape.WindowFor(i) == 0 ? (long)job.ContextTokens : shape.SlidingWindow);
            long bytes = rows * 2 * shape.KeyValueWidth * job.WeightBytes * job.ConcurrentSequences;
            Assert.Equal(bytes, PipelinePlanner.AttentionFileBytes(shape, job, s.Layers));
            Assert.Equal(bytes + PipelinePlanner.StoredBytes(shape, job, s.Layers),
                PipelinePlanner.DiskBytes(shape, job, s.Layers));
            total += bytes;
        }
        Assert.Equal(total, PipelinePlanner.AttentionFileBytes(shape, job, new(0, shape.Layers)));
        var full = new LayerRange(0, shape.Layers);
        Assert.Equal(PipelinePlanner.EstimateBytes(shape, job, full),
            PipelinePlanner.EstimateBytes(shape, job with { ContextTokens = shape.Context }, full));
        Assert.Throws<InvalidDataException>(() => (job with { AttentionPageTokens = -1 }).Validate(shape));
        Assert.Throws<InvalidDataException>(() => (job with { AttentionPageTokens = job.ContextTokens + 1 }).Validate(shape));
        var training = job with { AdapterRank = 2 };
        training.Validate(shape);
        Assert.Equal(1, training.EvaluationSlots);
        Assert.Equal(total / job.ConcurrentSequences, PipelinePlanner.AttentionFileBytes(shape, training, full));
        Assert.Equal(total, PipelinePlanner.AttentionFileBytes(shape, training with { InferenceOnly = true }, full));
    }

    [Fact]
    public void EvaluationCanPageWithoutPartitioningTheTrainingLabels()
    {
        var job = Job with { AdapterRank = 4, ConcurrentSequences = 3 };
        var all = new LayerRange(0, Shape.Layers);
        long weights = PipelinePlanner.StoredBytes(Shape, job, all);
        long cache = 2L * Shape.KeyValueWidth * Shape.Layers * job.ContextTokens * job.WeightBytes;
        var ample = PipelinePlanner.Fit(Shape, job, [Worker("a", 2200)], 1, new(), false, default);
        Assert.NotNull(ample.Placement);
        Assert.Equal(0, ample.Workload.AttentionPageTokens);

        var worker = Worker("a", 648, weights + cache);
        var fit = PipelinePlanner.Fit(Shape, job, [worker], 1, new(), false, default);
        Assert.NotNull(fit.Placement);
        Assert.True(fit.Workload.AttentionPageTokens > 0);
        Assert.False(fit.Workload.CheckpointActivations);
        Assert.Equal(job.ChunkTokens, fit.Workload.ChunkTokens);
        Assert.Equal(job.ConcurrentSequences, fit.Workload.ConcurrentSequences);
        Assert.Equal(job.ContextTokens, fit.Workload.ContextTokens);
        Assert.Equal(1, fit.Workload.EvaluationSlots);
        Assert.Equal(weights + cache, PipelinePlanner.DiskBytes(Shape, fit.Workload, all));
        var shortDisk = worker with { CacheLimitBytes = worker.CacheLimitBytes - 1 };
        Assert.Null(PipelinePlanner.Fit(Shape, job, [shortDisk], 1, new(), false, default).Placement);
    }

    [Fact]
    public void EvaluationPagingAndReplayRespectTheOriginalChunkAtTheMemoryLimit()
    {
        var job = Job with { AdapterRank = 4, ConcurrentSequences = 1 };
        var all = new LayerRange(0, Shape.Layers);
        var minimum = job with { AttentionPageTokens = 1, StreamWeights = true, CheckpointActivations = true };
        long memory = PipelinePlanner.EstimateBytes(Shape, minimum, all);
        long disk = PipelinePlanner.DiskBytes(Shape, minimum, all);
        var worker = Worker("a", 1, disk) with { MemoryBytes = memory };
        var fit = PipelinePlanner.Fit(Shape, job, [worker], 1, new(), false, default);
        var stage = Assert.Single(fit.Placement!.Stages);
        Assert.True(fit.Workload.CheckpointActivations);
        Assert.True(fit.Workload.StreamWeights);
        Assert.True(fit.Workload.AttentionPageTokens > 0);
        Assert.Equal(job.ChunkTokens, fit.Workload.ChunkTokens);
        Assert.Equal(job.ContextTokens, fit.Workload.ContextTokens);
        Assert.Equal(memory, stage.PeakBytes);
        Assert.Equal(stage.PeakBytes, PipelinePlanner.EstimateBytes(Shape, fit.Workload, stage.Layers));

        var shortMemory = worker with { MemoryBytes = memory - 1 };
        Assert.Null(PipelinePlanner.Fit(Shape, job, [shortMemory], 1, new(), false, default).Placement);
        var otherChunk = job with { ChunkTokens = job.ChunkTokens / 2 };
        Assert.NotNull(PipelinePlanner.Fit(Shape, otherChunk, [shortMemory], 1, new(), false, default).Placement);
    }

    [Fact]
    public void PagedAttentionCountsOnlyTheFullAttentionLayersInARecurrentTower()
    {
        var mixed = Shape with { QueryKeyNorm = true, Delta = new("rrrarrarrara", 2, 4, 64, 4, 32) };
        var job = Job with { AttentionPageTokens = 4 };
        Assert.Equal(0, PipelinePlanner.AttentionFileBytes(mixed, job, new(0, 3)));
        long cache = 4L * 2 * Shape.KeyValueWidth * Job.ContextTokens * Job.WeightBytes * Job.ConcurrentSequences;
        Assert.Equal(cache, PipelinePlanner.AttentionFileBytes(mixed, job, new(0, mixed.Layers)));
    }

    [Fact]
    public void ALocalWindowCanFitWithoutAnyDiskHistoryAtTheSameContextLength()
    {
        var shape = Shape with { SlidingWindow = 257 };
        var fit = PipelinePlanner.Fit(shape, Job, [Worker("pc", 280, PipelinePlanner.ModelBytes(shape, 2))],
            1, new(), false, default);
        Assert.NotNull(fit.Placement);
        Assert.Equal(Job.ContextTokens, fit.Workload.ContextTokens);
        Assert.True(fit.Workload.StreamWeights);
        Assert.Equal(0, fit.Workload.AttentionPageTokens);
    }
}
