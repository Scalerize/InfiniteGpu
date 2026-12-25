using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class StreamingPlacementTests
{
    private const long MiB = 1 << 20;
    private static readonly TransformerShape Shape = new(28, 1024, 3072, 16, 8, 64, 151936, 4096,
        true, false, 1_000_000, 1e-6, QueryKeyNorm: true);
    private static readonly Workload Job = new(128, 32, ReturnToEmbedding: true, SourceWeightBytes: 2);
    private static WorkerOffer Worker(string name, int memory, long storage = long.MaxValue) =>
        new(name, memory * MiB, 10e9, 1e9, .001, CacheLimitBytes: storage);

    [Fact]
    public void StreamOnlyAfterExhaustingResidentCohortsAndPromptTiling()
    {
        var large = new[] { Worker("alpha", 1536), Worker("beta", 1536) };
        var attempt = PipelinePlanner.Fit(Shape, Job, large, 0, new(), false, default);
        Assert.NotNull(attempt.Placement);
        Assert.False(attempt.Workload.StreamWeights);
        Assert.Equal(2, attempt.Placement.Stages.Count);
        var largeJob = Job with { ChunkTokens = 1024, ContextTokens = 1024, MatrixWorkspaceBytes = 512 * MiB };
        long fit128 = PipelinePlanner.EstimateBytes(Shape, largeJob with { ChunkTokens = 128, MatrixWorkspaceBytes = 0 },
            new(0, Shape.Layers));
        var one = new[] { Worker("only", checked((int)((fit128 + MiB - 1) / MiB))) };
        var smaller = PipelinePlanner.Fit(Shape, largeJob, one, 1, new(), false, default);
        Assert.NotNull(smaller.Placement);
        Assert.False(smaller.Workload.StreamWeights);
        Assert.Equal(0, smaller.Workload.MatrixWorkspaceBytes);
        Assert.InRange(smaller.Workload.ChunkTokens, 1, 1023);
        Assert.Equal(1024, smaller.Workload.ContextTokens);
    }

    [Fact]
    public void ModelLargerThanTheNetworkKeepsItsContextAndReadsOnlyAssignedWeights()
    {
        var machines = new[] { Worker("alpha", 360), Worker("beta", 285) };
        long stored = PipelinePlanner.StoredBytes(Shape, Job, new(0, Shape.Layers));
        Assert.True(stored > machines.Sum(m => m.MemoryBytes));
        var result = PipelinePlanner.Fit(Shape, Job, machines, 2, new(), false, default);
        Assert.NotNull(result.Placement);
        Assert.True(result.Workload.StreamWeights);
        Assert.Equal(Job.ContextTokens, result.Workload.ContextTokens);
        Assert.Equal(Job.ChunkTokens, result.Workload.ChunkTokens);
        Assert.Equal(2, result.Placement.Stages.Count);
        Assert.Equal(stored, result.Placement.Stages.Sum(s => PipelinePlanner.StoredBytes(Shape, result.Workload, s.Layers)));
        Assert.All(result.Placement.Stages, s =>
        {
            Assert.Equal(PipelinePlanner.EstimateBytes(Shape, result.Workload, s.Layers), s.PeakBytes);
            Assert.True(s.PeakBytes <= machines.Single(x => x.Id == s.Worker).MemoryBytes);
        });
    }

    [Fact]
    public void SwitchingToStreamingRestoresAsManyIndependentInputsAsFit()
    {
        var job = Job with { ConcurrentSequences = 64 };
        var shape = Shape with { Layers = 12 };
        var streamed = job with { StreamWeights = true, ConcurrentSequences = 5 };
        var whole = new LayerRange(0, shape.Layers);
        long limit = PipelinePlanner.EstimateBytes(shape, streamed, whole);
        var worker = new WorkerOffer("a", limit, 10e9, 1e9, 0);
        var fit = PipelinePlanner.Fit(shape, job, [worker], 1, new(InferenceSequences: 64), false, default);
        Assert.NotNull(fit.Placement);
        Assert.Equal(streamed, fit.Workload);
        Assert.Equal(limit, Assert.Single(fit.Placement.Stages).PeakBytes);
    }

    [Fact]
    public void NetworkObservationsAreSharedAcrossCapacityTrials()
    {
        var job = Job with { ConcurrentSequences = 64 };
        var observations = new HashSet<(string, string)>();
        var routing = new PlacementOptions(InferenceSequences: 64, ObservedLink: (a, b) =>
        {
            Assert.True(observations.Add((a, b)));
            return null;
        });
        var devices = new[] { Worker("alpha", 300), Worker("beta", 295) };
        var fit = PipelinePlanner.Fit(Shape, job, devices, 2, routing, false, default);
        Assert.NotNull(fit.Placement);
        Assert.True(fit.Workload.StreamWeights);
        Assert.InRange(fit.Workload.ConcurrentSequences, 2, 63);
        Assert.Equal(2, observations.Count);
    }

    [Fact]
    public void FallbackDoesNotOverrideDiskOrRuntimeLimits()
    {
        long required = PipelinePlanner.StoredBytes(Shape, Job, new(0, Shape.Layers));
        Assert.Null(PipelinePlanner.Fit(Shape, Job, [Worker("A", 384, required - 1)], 1, new(), false, default).Placement);
        Assert.Null(PipelinePlanner.Fit(Shape, Job, [Worker("A", 192)], 1, new(), false, default).Placement);
        var fits = PipelinePlanner.Fit(Shape, Job, [Worker("A", 384, required)], 1, new(), false, default);
        Assert.NotNull(fits.Placement);
        Assert.True(fits.Workload.StreamWeights);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StreamedAdaptersKeepLabelsAndRespectActivationAndDiskBudgets(bool inferenceOnly)
    {
        var training = Job with { AdapterRank = 4, ConcurrentSequences = 2,
            InferenceOnly = inferenceOnly, MatrixWorkspaceBytes = 20 * MiB };
        var devices = new[] { Worker("alpha", 445), Worker("beta", 355) };
        var fit = PipelinePlanner.Fit(Shape, training, devices, 2, new(), false, default);
        Assert.NotNull(fit.Placement);
        Assert.True(fit.Workload.StreamWeights);
        Assert.Equal(0, fit.Workload.MatrixWorkspaceBytes);
        Assert.Equal(training.ChunkTokens, fit.Workload.ChunkTokens);
        Assert.Equal(training.AdapterRank, fit.Workload.AdapterRank);
        Assert.Equal(training.Training, fit.Workload.Training);
        var required = PipelinePlanner.StoredBytes(Shape, training, new(0, Shape.Layers));
        Assert.True(required > devices.Sum(d => d.MemoryBytes));
        Assert.Null(PipelinePlanner.Fit(Shape, training, [Worker("A", 768, required - 1)], 1, new(), false, default).Placement);
        Assert.Null(PipelinePlanner.Fit(Shape, training, [Worker("B", 198)], 1, new(), false, default).Placement);
        var ample = PipelinePlanner.Fit(Shape, training, [Worker("A", 8192)], 1, new(), false, default);
        Assert.NotNull(ample.Placement);
        Assert.False(ample.Workload.StreamWeights);
    }

    [Fact]
    public void UnequalGgufSizesNeverOverbookAWorkersDisk()
    {
        var shape = Shape with { Layers = 9, Vocabulary = 1024 };
        var codes = WeightLayout.ForStage(shape, new(0, shape.Layers), false)
            .Select(t => (byte)(t.Dimensions.Length == 1 || t.Name.Contains(".layers.4.") ? GgmlType.F32 : GgmlType.Q4_K))
            .ToArray();
        shape = shape with { Storage = new(codes, false) };
        var job = Job with { StreamWeights = true };
        int plans = 0, rejected = 0;
        var random = new Random(0x71e);
        for (int i = 0; i < 80; ++i)
        {
            int machines = random.Next(3, 7);
            long capacity = random.Next(20, 72) * MiB;
            var workers = Enumerable.Range(0, machines).Select(n => Worker($"pc-{n}", 512, capacity)).ToArray();
            var plan = PipelinePlanner.Fit(shape, job, workers, machines, new(), false, default).Placement;
            bool possible = CanPartition(0, machines);
            Assert.Equal(possible, plan != null);
            if (plan == null) { rejected++; continue; }
            plans++;
            int at = 0;
            foreach (var stage in plan.Stages)
            {
                Assert.Equal(at, stage.Layers.Start);
                Assert.InRange(PipelinePlanner.DiskBytes(shape, job, stage.Layers), 1, capacity);
                at = stage.Layers.End;
            }
            Assert.Equal(shape.Layers, at);

            bool CanPartition(int start, int left)
            {
                if (left == 0) return start == shape.Layers;
                for (int end = start + 1; end <= shape.Layers - left + 1; end++)
                {
                    if (PipelinePlanner.DiskBytes(shape, job, new(start, end - start)) > capacity) break;
                    if (CanPartition(end, left - 1)) return true;
                }
                return false;
            }
        }
        Assert.True(plans > 0 && rejected > 0);
    }
}
