using System.Text.Json;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class ProjectionRetentionTests
{
    private static readonly TransformerShape Dense = new(12, 512, 1536, 8, 4, 64, 8192, 4096,
        false, false, 1e6, 1e-6);
    private static readonly Workload Job = new(128, 16, Frames: 32, SourceWeightBytes: 2);
    private static readonly LayerRange Whole = new(0, Dense.Layers);

    private static WorkerOffer Offer(string name, long capacity) => new(name, capacity, 10e9, 100e6, .001);

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void FillsOnlyTheLeftoverCapacityWithoutChangingTheAssignment(bool tied, bool returnToEmbedding)
    {
        var model = Dense with { Tied = tied };
        var job = Job with { ReturnToEmbedding = returnToEmbedding };
        WorkerOffer[] offers = [Offer("A", 245L << 20), Offer("B", 269L << 20)];
        var fit = PipelinePlanner.Fit(model, job, offers, 2, new(), false, default);
        Assert.NotNull(fit.Placement);
        var selected = fit.Workload;
        var retained = Assert.IsType<ProjectionRetention>(selected.ResidentProjections);
        Assert.True(retained.Layers.Contains('1'));
        Assert.True(retained.Layers.Contains('0'));
        Assert.Equal(selected, JsonSerializer.Deserialize<Workload>(JsonSerializer.Serialize(selected)));
        var streamed = selected with { ResidentProjections = null };
        var reference = PipelinePlanner.Plan(model, streamed, offers, 2);
        Assert.Equal(reference.ProjectedSeconds, fit.Placement.ProjectedSeconds);
        foreach (var (stage, baseline) in fit.Placement.Stages.Zip(reference.Stages))
        {
            var range = stage.Layers;
            Assert.Equal(stage with { PeakBytes = baseline.PeakBytes }, baseline);
            long extra = WeightLayout.Enumerate(model, range, returnToEmbedding)
                .Where(t => t.Dimensions.Length == 2 && retained.Includes(t.Name, "model.layers.",
                    tied ? WeightLayout.Embedding : WeightLayout.Output))
                .Where(t => !(range.Start == 0 && t.Name == WeightLayout.Embedding && !returnToEmbedding))
                .Sum(t => t.Elements * selected.WeightBytes);
            Assert.Equal(baseline.PeakBytes + extra, stage.PeakBytes);
            Assert.Equal(PipelinePlanner.EstimateBytes(model, selected, range), stage.PeakBytes);
            Assert.True(stage.PeakBytes <= offers.Single(o => o.Id == stage.Worker).MemoryBytes);
            Assert.Equal(PipelinePlanner.DiskBytes(model, streamed, range),
                PipelinePlanner.DiskBytes(model, selected, range));
        }
    }

    [Theory]
    [InlineData(ExpertPacking.FusedGateUp, true)]
    [InlineData(ExpertPacking.Stacked, false)]
    [InlineData(ExpertPacking.Numbered, true)]
    [InlineData(ExpertPacking.Separate, false)]
    public void RoutedExpertsStayOnDiskEvenWhenAllAlwaysUsedMatricesFit(ExpertPacking packing, bool gguf)
    {
        var model = Dense with
        {
            Experts = new(32, 3, 512, 256, "eedeeedeedee", packing, true, "silu")
        };
        var logical = WeightLayout.Enumerate(model, Whole, false).ToArray();
        var encoding = logical.Select(t => (byte)(!gguf ? GgmlType.Bf16 :
            t.Dimensions.Length == 1 || t.Dimensions[^1] % 256 != 0 ? GgmlType.F32 : GgmlType.Q4_K)).ToArray();
        model = model with { Storage = new(encoding, false, gguf) };
        var reference = Job with { StreamWeights = true };
        long expected = logical.Where(t => t.Dimensions.Length == 2 && !t.Name.Contains(".experts.") &&
            t.Name != WeightLayout.Embedding).Sum(t => t.Elements * Job.WeightBytes);
        long capacity = PipelinePlanner.EstimateBytes(model, reference, Whole) + expected;
        var result = PipelinePlanner.Fit(model, Job, [Offer("A", capacity)], 1, new(), false, default);
        var selected = result.Workload;
        var retained = Assert.IsType<ProjectionRetention>(selected.ResidentProjections);
        Assert.Equal(new string('1', model.Layers), retained.Layers);
        Assert.True(retained.Head);
        foreach (var t in logical.Where(t => t.Name.Contains(".experts.")))
            Assert.False(retained.Includes(t.Name, "model.layers.", WeightLayout.Output));
        Assert.Equal(capacity, Assert.Single(result.Placement!.Stages).PeakBytes);
        Assert.Equal(capacity, PipelinePlanner.EstimateBytes(model, selected, Whole));
        Assert.Equal(PipelinePlanner.StoredBytes(model, reference, Whole),
            PipelinePlanner.StoredBytes(model, selected, Whole));
        var rerouted = PipelinePlanner.Fit(model, selected, [Offer("B", capacity - expected)], 1, new(), false, default);
        Assert.Equal(reference, rerouted.Workload);
        Assert.Equal(capacity - expected, Assert.Single(rerouted.Placement!.Stages).PeakBytes);
        Assert.False(retained.ExpertReaders);
        long readers = ProjectionRetention.ReaderBytes(model, Whole);
        Assert.Equal(!model.Experts!.Stacked, readers > 0);
        if (readers == 0) return;
        var warmed = PipelinePlanner.Fit(model, Job, [Offer("A", capacity + readers)], 1, new(), false, default);
        Assert.Equal(retained with { ExpertReaders = true }, warmed.Workload.ResidentProjections);
        Assert.Equal(capacity + readers, Assert.Single(warmed.Placement!.Stages).PeakBytes);
        Assert.Equal(capacity + readers, PipelinePlanner.EstimateBytes(model, warmed.Workload, Whole));
        var capped = PipelinePlanner.Fit(model, Job, [Offer("A", capacity + readers - 1)], 1, new(), false, default);
        Assert.Equal(result.Workload, capped.Workload);
    }

    [Fact]
    public void CanRetainOnlyOneFusedComponentWithoutReadingIndividualExperts()
    {
        var model = Dense with { Experts = new(64, 4, 1024, 128, "eeeeeeeeeeee", ExpertPacking.Separate, true, "silu") };
        var tensors = WeightLayout.Enumerate(model, Whole, false).ToArray();
        model = model with { Storage = new(tensors.Select(_ => (byte)GgmlType.Bf16).ToArray(), false, false) };
        long baseline = PipelinePlanner.EstimateBytes(model, Job with { StreamWeights = true }, Whole);
        foreach (char component in new[] { ProjectionRetention.Attention, ProjectionRetention.FeedForward })
        {
            long bytes = ProjectionRetention.LayerBytes(model, 0, Job.WeightBytes, component);
            long cap = baseline + bytes;
            var result = PipelinePlanner.Fit(model, Job, [Offer("A", cap)], 1, new(), false, default);
            var retention = Assert.IsType<ProjectionRetention>(result.Workload.ResidentProjections);
            Assert.Equal(component + new string('0', model.Layers - 1), retention.Layers);
            Assert.Equal(cap, Assert.Single(result.Placement!.Stages).PeakBytes);
            Assert.Equal(cap, PipelinePlanner.EstimateBytes(model, result.Workload, Whole));
            var selected = tensors.Where(t => t.Dimensions.Length == 2 &&
                retention.Includes(t.Name, "model.layers.", WeightLayout.Output)).ToArray();
            Assert.Equal(bytes, selected.Sum(t => t.Elements * Job.WeightBytes));
            Assert.All(selected, t =>
            {
                Assert.DoesNotContain(".experts.", t.Name);
                Assert.Equal(component == ProjectionRetention.Attention, t.Name.Contains(".self_attn."));
            });
        }
    }

    [Fact]
    public void OptionalCachesRespectASingleProcessBudgetAcrossStages()
    {
        WorkerOffer[] offers = [Offer("A", 245L << 20), Offer("B", 269L << 20)];
        var baseline = PipelinePlanner.Plan(Dense, Job with { StreamWeights = true }, offers, 2);
        long bytes = baseline.Stages.Sum(s => s.PeakBytes);
        long add = ProjectionRetention.LayerBytes(Dense, 0, Job.WeightBytes);
        foreach (long extra in new[] { 0, add - 1, add, 2 * add })
        {
            var options = new PlacementOptions { SharedMemoryBytes = bytes + extra };
            var result = PipelinePlanner.Fit(Dense, Job, offers, 2, options, false, default);
            Assert.NotNull(result.Placement);
            Assert.InRange(result.Placement.Stages.Sum(s => s.PeakBytes), bytes, bytes + extra);
            long minimum = ProjectionRetention.LayerBytes(Dense, 0, Job.WeightBytes, ProjectionRetention.Attention);
            Assert.Equal(extra >= minimum, result.Workload.ResidentProjections != null);
        }
    }

    [Theory]
    [InlineData(false, 4)]
    [InlineData(true, 12)]
    public void ReusesAcrossPromptsAndAmortizesTheActualStorageExpansion(bool compressed, int count)
    {
        var model = Dense;
        if (compressed)
        {
            var types = WeightLayout.Enumerate(model, Whole, false)
                .Select(t => (byte)(t.Dimensions.Length == 2 ? GgmlType.Q4_K : GgmlType.F32)).ToArray();
            model = model with { Storage = new(types, false) };
        }
        WorkerOffer[] offers = [Offer("A", 256L << 20)];
        var job = Job with { Frames = count };
        var brief = PipelinePlanner.Fit(model, job, offers, 1, new(), false, default);
        Assert.NotNull(brief.Placement);
        Assert.Null(brief.Workload.ResidentProjections);
        var many = PipelinePlanner.Fit(model, job, offers, 1, new(InferenceSequences: 3), false, default);
        Assert.NotNull(many.Placement);
        Assert.NotNull(many.Workload.ResidentProjections);
        Assert.Equal(brief.Workload, many.Workload with { ResidentProjections = null });
        Assert.InRange(many.Placement.Stages[0].PeakBytes, brief.Placement.Stages[0].PeakBytes + 1, offers[0].MemoryBytes);
    }

    [Fact]
    public void NoAutomaticPromotionForAForcedStreamOrSingleVisit()
    {
        var worker = Offer("A", 256L << 20);
        foreach (var job in new[] { Job with { StreamWeights = true }, Job with { Frames = 1 } })
        {
            var result = PipelinePlanner.Fit(Dense, job, [worker], 1, new(), false, default);
            Assert.NotNull(result.Placement);
            Assert.True(result.Workload.StreamWeights);
            Assert.Null(result.Workload.ResidentProjections);
            Assert.DoesNotContain("ResidentProjections", JsonSerializer.Serialize(result.Workload));
        }
        foreach (string pattern in new[] { "0", "11111111111x", "111111111111" })
        {
            var invalid = Job with { StreamWeights = pattern != "111111111111", ResidentProjections = new(pattern, true) };
            Assert.Throws<InvalidDataException>(() => invalid.Validate(Dense));
        }
    }
}
