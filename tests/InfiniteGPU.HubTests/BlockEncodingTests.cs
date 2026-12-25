using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class BlockEncodingTests
{
    private const long MiB = 1 << 20;
    private static readonly TransformerShape Shape = new(2, 32, 64, 2, 1, 16, 64, 256, false, false, 5000, 1e-5);

    [Fact]
    public void PackedScaleAndExponentStorageAreVerifiedIndependently()
    {
        WeightSlice values = new("linear.weight", "a", 0, 32, "U8", [2, 16]);
        WeightSlice scales = new("linear.weight_scale", "b", 0, 4, "F8_E4M3", [2, 2]);
        WeightSlice global = new("linear.weight_scale_2", "c", 0, 4, "F32", []);
        var index = new BlockMatrixIndex([values, scales, global]);
        var matrix = Assert.IsType<BlockMatrix>(index.For(values.Name));
        Assert.Same(matrix, index.For(scales.Name));
        Assert.Same(matrix, index.For(global.Name));
        Assert.Equal(2, matrix.Rows);
        Assert.Equal(32, matrix.Columns);
        Assert.Equal(40, matrix.Bytes);
        Assert.Throws<NotSupportedException>(() => new BlockMatrixIndex([values, scales]));
        Assert.Throws<NotSupportedException>(() => new BlockMatrixIndex([values, scales with { Dimensions = [1, 4] }, global]));
        Assert.Throws<NotSupportedException>(() => new BlockMatrixIndex([values, scales, global with { DType = "I32" }]));
        values = values with { Length = 64, DType = "F8_E4M3", Dimensions = [2, 32] };
        scales = scales with { Name = "linear.weight_scale_inv", Length = 2, DType = "U8", Dimensions = [2, 1] };
        Assert.Equal(BlockEncoding.MxFp8, new BlockMatrixIndex([values, scales]).For(values.Name)!.Encoding);
    }

    [Fact]
    public void InvalidFp8ValuesCannotEnterAnActivation()
    {
        Assert.Throws<InvalidDataException>(() => BlockMatrixReader.DecodeNvFp4(new byte[8], [0x7f], 1, new float[16]));
        Assert.Throws<InvalidDataException>(() => BlockMatrixReader.DecodeNvFp4(new byte[7], [0x38], 1, new float[16]));
        Assert.Throws<InvalidDataException>(() => BlockMatrixReader.DecodeMxFp8(new byte[32], [255], new float[32]));
        var payload = new byte[32];
        payload[27] = 0xff;
        Assert.Throws<InvalidDataException>(() => BlockMatrixReader.DecodeMxFp8(payload, [127], new float[32]));
        payload[27] = 0x7e;
        Assert.Throws<InvalidDataException>(() => BlockMatrixReader.DecodeMxFp8(payload, [254], new float[32]));
    }

    [Fact]
    public void TokenizerOnlyChangesLeaderMemoryAndRawFileSpace()
    {
        var job = new Workload(64, 8);
        var withTokenizer = job.WithTokenizer(3 * MiB, 16);
        foreach (var range in new[] { new LayerRange(0, 1), new(1, 1), new(0, 2) })
        {
            long file = range.Start == 0 ? 3 * MiB : 0;
            Assert.Equal(file * 16, PipelinePlanner.EstimateBytes(Shape, withTokenizer, range) -
                PipelinePlanner.EstimateBytes(Shape, job, range));
            Assert.Equal(file, PipelinePlanner.DiskBytes(Shape, withTokenizer, range) -
                PipelinePlanner.DiskBytes(Shape, job, range));
            Assert.Equal(PipelinePlanner.StoredBytes(Shape, job, range), PipelinePlanner.StoredBytes(Shape, withTokenizer, range));
        }
        Assert.Throws<ArgumentOutOfRangeException>(() => job.WithTokenizer(-1, 16));
        Assert.Throws<OverflowException>(() => job.WithTokenizer(long.MaxValue, 16));
    }

    [Fact]
    public void FeedbackSuffixStaysTogetherAndIsChargedToOneDisk()
    {
        var network = new PipelineNetwork(PipelineFamily.Causal, 4, 32, 64, 2, 256);
        var blocks = Enumerable.Repeat(new BlockFootprint(0, 10 * MiB), network.Blocks).ToArray();
        var layout = new PipelineLayout(network, blocks, default, MiB) { Feedback = new(2, Shape, 4) };
        var budget = new GenerationBudget(8, 3, 8);
        var stages = Planner(41).Plan(0, 0, 10, 1, budget);
        Assert.Equal(2, stages.Length);
        Assert.Equal(new LayerRange(2, 4), stages[^1].Stage.Range);
        Assert.Equal(41 * MiB, stages[^1].Stage.DownloadBytes);
        Assert.Throws<StageCapacityException>(() => Planner(40).Plan(0, 0, 10, 1, budget));
        var single = Planner(40).Plan(0, 0, 10, 1, budget with { MaxNewTokens = 1 });
        Assert.All(single, p => Assert.True(p.Stage.DownloadBytes <= 40 * MiB));
        Assert.Equal(60 * MiB, single.Sum(p => p.Stage.DownloadBytes - MiB));

        DevicePlanner Planner(long disk) => new(layout, 192 * MiB, new long[blocks.Length],
            [new(Guid.NewGuid(), 512 * MiB, disk * MiB, 20, 100, 1, false)], 0, 0);
    }
}
