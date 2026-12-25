using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class TrainingWorkspaceTests
{
    private static readonly TransformerShape Shape = new(2, 512, 2048, 8, 4, 64, 32000, 4096,
        true, false, 10000, 1e-5);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StreamedBlockProjectionsDoNotReserveDenseTransforms(bool training)
    {
        const long limit = 128L << 20;
        const ProjectionStorage block = ProjectionStorage.NvFp4WithInput;
        var layer = new GatedLayerStorage(block, block, block, block, block, block, block, block);
        var storage = new GatedStorage(ProjectionStorage.Float, ProjectionStorage.MxFp8, [layer, layer], "BF16");
        var packed = Shape with { Tied = false, Gated = storage };
        var mixed = packed with { Gated = storage with { Layers = [layer, layer with { Up = ProjectionStorage.Half }] } };
        long baseline = MatrixShape.DecoderBytes(Shape, 512, limit, training);
        Assert.True(baseline > 0);
        Assert.Equal(0, MatrixShape.DecoderBytes(packed, 512, limit, training));
        Assert.Equal(baseline, MatrixShape.DecoderBytes(mixed, 512, limit, training));
        Assert.Equal(baseline, MatrixShape.DecoderBytes(packed with
        {
            Gated = storage with { Head = ProjectionStorage.Float }
        }, 512, limit, training));
    }

    [Fact]
    public void ReverseOnlyProductCanUseACompactBatchWithinAnOddTokenLimit()
    {
        var fused = new MatrixShape(128, Shape.Width, 2 * Shape.Expansion);
        var derivative = fused.ForInputGradient();
        Assert.False(fused.WorthMeasuring);
        Assert.True(derivative.WorthMeasuring);
        long limit = derivative.TrialBytes;
        Assert.Equal(0, MatrixShape.DecoderBytes(Shape, 128, limit));
        Assert.Equal(limit, MatrixShape.DecoderBytes(Shape, 129, limit, training: true));
        Assert.Equal((derivative with { Rows = 126 }).TrialBytes,
            MatrixShape.DecoderBytes(Shape, 129, limit - 1, training: true));
        Assert.Equal(0, MatrixShape.DecoderBytes(Shape, 124, limit, training: true));
    }

    [Fact]
    public void OptionalTrainingWorkspaceIsShedBeforeChangingConcurrencyOrStreaming()
    {
        var job = new Workload(256, 129, ConcurrentSequences: 2, AdapterRank: 4, ReturnToEmbedding: true);
        var full = new LayerRange(0, Shape.Layers);
        long required = PipelinePlanner.EstimateBytes(Shape, job, full);
        var optimized = job with { MatrixWorkspaceBytes = MatrixShape.DecoderBytes(Shape, 129, 128L << 20, true) };
        long maximum = PipelinePlanner.EstimateBytes(Shape, optimized, full);
        Assert.Equal(required + optimized.MatrixWorkspaceBytes, maximum);
        Assert.True(maximum > required);
        foreach (long capacity in new[] { required, maximum })
        {
            var offer = new WorkerOffer("train", capacity, 10e9, 1e9, .001);
            var attempt = PipelinePlanner.Fit(Shape, optimized, [offer], 1, new(), false, default);
            Assert.NotNull(attempt.Placement);
            Assert.Equal(capacity == required ? job : optimized, attempt.Workload);
            Assert.Equal(capacity, Assert.Single(attempt.Placement.Stages).PeakBytes);
        }
    }
}
