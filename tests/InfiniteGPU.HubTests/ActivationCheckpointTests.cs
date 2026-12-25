using System.Text.Json;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class ActivationCheckpointTests
{
    private static readonly TransformerShape Shape = new(8, 512, 2048, 8, 4, 64, 32000, 4096,
        true, false, 10000, 1e-5);
    private static readonly Workload Training = new(256, 64, AdapterRank: 4, ReturnToEmbedding: true);

    [Fact]
    public void FallbackOnlyReplaysWhenTheSameTrainingSequenceNoLongerFitsWithStreamedWeights()
    {
        var range = new LayerRange(0, Shape.Layers);
        var streamed = Training with { StreamWeights = true };
        var checkpointed = streamed with { CheckpointActivations = true };
        long last = long.MaxValue;
        foreach (var expected in new[] { Training, streamed, checkpointed })
        {
            long bytes = PipelinePlanner.EstimateBytes(Shape, expected, range);
            Assert.True(bytes < last);
            var attempt = Fit(bytes);
            Assert.NotNull(attempt.Placement);
            Assert.Equal(expected, attempt.Workload);
            var stage = Assert.Single(attempt.Placement.Stages);
            Assert.Equal(bytes, stage.PeakBytes);
            int groupSize = PipelinePlanner.CheckpointLayers(Shape, expected, range);
            Assert.Equal(expected.CheckpointActivations, groupSize < range.Count);
            Assert.Equal(PipelinePlanner.DiskBytes(Shape, Training, range),
                PipelinePlanner.DiskBytes(Shape, expected, range));
            last = bytes;
        }
        var impossible = Fit(last - 1);
        Assert.Null(impossible.Placement);
        Assert.Equal(Training.ChunkTokens, impossible.Workload.ChunkTokens);

        PlacementAttempt Fit(long bytes) =>
            PipelinePlanner.Fit(Shape, Training, [new("PC", bytes, 10e9, 1e9, .001)], 1, new(), false, default);
    }

    private static TransformerShape QuantizedDecoder(int count)
    {
        const ProjectionStorage matrix = ProjectionStorage.NvFp4WithInput;
        const ProjectionStorage edge = ProjectionStorage.NvFp4Scalar;
        var block = new GatedLayerStorage(matrix, matrix, matrix, matrix, matrix, matrix, matrix, matrix);
        return new TransformerShape(count, 6656, 19968, 32, 2, 128, 202048, 1048576,
            false, false, 1_000_000, 1e-5, SlidingWindow: 2048, WindowPattern: string.Concat(Enumerable.Repeat("sssf", 13))[..count])
        {
            Gated = new(edge, edge, Enumerable.Repeat(block, count).ToArray(), "BF16")
        };
    }

    [Theory]
    [InlineData(1040, false, false)]
    [InlineData(950, true, false)]
    [InlineData(851, false, true)]
    public void VocabularyFallbackKeepsAutogradAndCpuScratchWithinTheOffer(long capacity, bool stream, bool replay)
    {
        var shape = QuantizedDecoder(2);
        var job = new Workload(256, 128, AdapterRank: 4, SourceWeightBytes: 2).WithTokenizer(28129897, 16);
        WorkerOffer worker = new("A", capacity << 20, 20e9, 100e6, .001);
        var attempt = PipelinePlanner.Fit(shape, job, [worker], 1, new(), false, default);
        Assert.NotNull(attempt.Placement);
        var selected = attempt.Workload;
        var stage = Assert.Single(attempt.Placement.Stages);
        Assert.True(stage.PeakBytes <= worker.MemoryBytes);
        Assert.Equal(stream, selected.StreamWeights);
        Assert.Equal(replay, selected.CheckpointActivations);
        Assert.Equal(job.ChunkTokens, selected.ChunkTokens);
        if (!stream && !replay) return;

        int completeRows = VocabularyTiles.TokenRows(shape, selected);
        int vocabulary = VocabularyTiles.Columns(shape.Vocabulary, shape.Width, job.ChunkTokens);
        long head = VocabularyTiles.TrainingBytes(shape, selected);
        Assert.True(completeRows > 0 && vocabulary > 0);
        Assert.True(head >= 8L * completeRows * shape.Vocabulary * sizeof(float));
        Assert.True(head >= (2L * vocabulary + 3L * shape.Width) * job.ChunkTokens * sizeof(float));
        Assert.True(head < VocabularyTiles.TrainingBytes(shape, job));
    }

    [Fact]
    public void LargeQuantizedDecoderKeepsAllItsLabelsAndDownloadsEachLayerOnce()
    {
        var model = QuantizedDecoder(52);
        var job = new Workload(2048, 128, AdapterRank: 4, SourceWeightBytes: 2).WithTokenizer(28129897, 16);
        WorkerOffer[] offers = [Offer("A", 1080), Offer("B", 1062)];
        var attempt = PipelinePlanner.Fit(model, job, offers, 2, new(), false, default);
        Assert.NotNull(attempt.Placement);
        Assert.Equal(job with { CheckpointActivations = true }, attempt.Workload with { CheckpointPattern = null });
        Assert.NotNull(attempt.Workload.CheckpointPattern);
        var received = JsonSerializer.Deserialize<Workload>(JsonSerializer.Serialize(attempt.Workload));
        Assert.Equal(attempt.Workload, received);
        received!.Validate(model);
        Assert.Equal([26, 26], attempt.Placement.Stages.Select(stage => stage.Layers.Count));
        long bytes = 0;
        foreach (var stage in attempt.Placement.Stages)
        {
            var offer = offers.Single(item => item.Id == stage.Worker);
            Assert.InRange(stage.PeakBytes, 1, offer.MemoryBytes);
            var range = stage.Layers;
            int group = PipelinePlanner.CheckpointLayers(model, received, range);
            Assert.InRange(group, 2, range.Count - 1);
            Assert.Equal(PipelinePlanner.EstimateBytes(model, received, range), stage.PeakBytes);
            var larger = received with { CheckpointPattern = new string('r', range.End - group - 1) +
                new string('k', model.Layers - range.End + group + 1) };
            Assert.True(PipelinePlanner.EstimateBytes(model, larger, range) > offer.MemoryBytes);
            Assert.True(PipelinePlanner.EstimateBytes(model, job, range) > offer.MemoryBytes);
            Assert.InRange(PipelinePlanner.DiskBytes(model, attempt.Workload, range), 1, offer.CacheLimitBytes);
            bytes += PipelinePlanner.StoredBytes(model, attempt.Workload, range);
        }
        Assert.Equal(PipelinePlanner.ModelBytes(model, 2), bytes);

        static WorkerOffer Offer(string name, long capacity) =>
            new(name, capacity << 20, 20e9, 100e6, .001, Cached: false, CacheLimitBytes: 8L << 30);
    }

    [Theory]
    [InlineData(2, 1)]
    [InlineData(4, 3)]
    public void GroupSizesAreMonotoneInMemoryAndIncludeExtraResidualActivations(int weightBytes, int concurrency)
    {
        var shape = Shape with { Layers = 129 };
        var alternate = shape with { Residuals = new(false, "silu", 1, 1, 10000, null, false) };
        var normal = Training with { WeightBytes = weightBytes, ConcurrentSequences = concurrency };
        var replay = normal with { CheckpointActivations = true };
        int maxGroup = 0;
        long previous = 0;
        for (int count = 1; count <= shape.Layers; count++)
        {
            var layers = new LayerRange(0, count);
            long baseline = PipelinePlanner.EstimateBytes(shape, normal, layers);
            long retained = PipelinePlanner.EstimateBytes(shape, replay, layers);
            long alternatePeak = PipelinePlanner.EstimateBytes(alternate, normal, layers);
            long extraWeights = 2L * shape.Width * count * weightBytes;
            long extraScratch = 4L * shape.Width * normal.ChunkTokens * (count + 1) * sizeof(float) * concurrency;
            Assert.Equal(baseline + extraWeights + extraScratch, alternatePeak);
            Assert.InRange(retained, previous, baseline);
            maxGroup = Math.Max(maxGroup, PipelinePlanner.CheckpointLayers(shape, replay, layers));
            previous = retained;
        }
        Assert.True(maxGroup > 1);
    }

    [Fact]
    public void CheckpointsRoundTripOnlyForTrainingAndKeepOldMessagesUnchanged()
    {
        var options = JsonSerializerOptions.Web;
        string original = JsonSerializer.Serialize(Training, options);
        Assert.DoesNotContain("checkpointActivations", original);
        Assert.Equal(Training, JsonSerializer.Deserialize<Workload>(original, options));
        var replay = Training with { CheckpointActivations = true };
        string encoded = JsonSerializer.Serialize(replay, options);
        Assert.Equal(replay, JsonSerializer.Deserialize<Workload>(encoded, options));
        Assert.Throws<InvalidDataException>(() => (replay with { InferenceOnly = true }).Validate(Shape));
        Assert.Throws<InvalidDataException>(() => (replay with { AdapterRank = 0 }).Validate(Shape));
        Assert.Throws<InvalidDataException>(() => (Training with { CheckpointPattern = "rrrrrrrk" }).Validate(Shape));
        Assert.Throws<InvalidDataException>(() => (replay with { CheckpointPattern = "rrr" }).Validate(Shape));
        Assert.Throws<InvalidDataException>(() => (replay with { CheckpointPattern = "rrxrrrrk" }).Validate(Shape));
        Assert.Throws<InvalidDataException>(() => (replay with { CheckpointPattern = "rrrrrrrr" }).Validate(Shape));
    }
}
