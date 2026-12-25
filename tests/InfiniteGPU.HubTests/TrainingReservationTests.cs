using System.Text.Json;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class TrainingReservationTests
{
    private static readonly DecoderConfig Config = new()
    {
        ModelType = "llama", NumHiddenLayers = 12, HiddenSize = 512, IntermediateSize = 1024,
        NumAttentionHeads = 8, NumKeyValueHeads = 2, MaxPositionEmbeddings = 131072, VocabSize = 4096
    };
    private static readonly Workload Training = new(65536, 64, 3, 4, SourceWeightBytes: 2);
    private static readonly LayerRange All = new(0, Config.NumHiddenLayers);

    [Fact]
    public void MixedAndLegacyLeasesStillReserveEvaluationSpace()
    {
        var shape = Config.Shape;
        var limited = Training with { TrainingOnly = true };
        var bytes = PipelinePlanner.StoredBytes(shape, limited, All);
        var worker = new WorkerOffer("a", 648L << 20, 1e9, 1e9, 0, CacheLimitBytes: bytes);
        var fit = PipelinePlanner.Fit(shape, limited, [worker], 1, new(), false, default);
        var stage = Assert.Single(fit.Placement!.Stages);
        Assert.Equal(0, fit.Workload.EvaluationSlots);
        Assert.Equal(0, fit.Workload.AttentionPageTokens);
        Assert.Equal(0, PipelinePlanner.AttentionFileBytes(shape, fit.Workload, All));
        Assert.Equal(bytes, PipelinePlanner.DiskBytes(shape, fit.Workload, All));
        Assert.Equal(Training.ChunkTokens, fit.Workload.ChunkTokens);
        Assert.Equal(Training.ConcurrentSequences, fit.Workload.ConcurrentSequences);
        Assert.Equal(stage.PeakBytes,
            PipelinePlanner.EstimateBytes(shape, fit.Workload with { ContextTokens = shape.Context }, All));
        Assert.True(PipelinePlanner.EstimateBytes(shape, Training, All) > worker.MemoryBytes);

        var old = JsonSerializer.SerializeToElement(Training, JsonSerializerOptions.Web);
        Assert.False(old.TryGetProperty("trainingOnly", out _));
        Assert.False(old.TryGetProperty("evaluationSlots", out _));
        var mixed = old.Deserialize<Workload>(JsonSerializerOptions.Web)!;
        Assert.False(mixed.TrainingOnly);
        Assert.Equal(1, mixed.EvaluationSlots);
        Assert.Null(PipelinePlanner.Fit(shape, mixed, [worker], 1, new(), false, default).Placement);
    }

    [Fact]
    public void BothEndsRejectGenerationOrPagingWithNoReservedHistory()
    {
        var model = new HubRevision("test/checkpoint", new string('a', 40), false, Config);
        var work = Training with { TrainingOnly = true };
        var original = new ClusterJob(Guid.NewGuid(), model, work, [All], 0, 2, .001, 10, 4 << 20);
        var job = JsonSerializer.SerializeToElement(original, JsonSerializerOptions.Web)
            .Deserialize<ClusterJob>(JsonSerializerOptions.Web)!;
        Assert.True(job.Workload.TrainingOnly);
        job.ValidatePurpose();
        Assert.Throws<InvalidDataException>(() => (job with { Epochs = 0 }).ValidatePurpose());
        Assert.Throws<InvalidDataException>(() => (job with { MaxNewTokens = 1 }).ValidatePurpose());
        foreach (var invalid in new[]
        {
            work with { AdapterRank = 0 }, work with { InferenceOnly = true }, work with { AttentionPageTokens = 1 }
        })
        {
            Assert.Throws<InvalidDataException>(() => (job with { Workload = invalid }).ValidatePurpose());
            Assert.Throws<InvalidDataException>(() => invalid.Validate(Config.Shape));
        }
    }
}
