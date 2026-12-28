using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class MelFilterTests
{
    internal static TensorProto[] Parameters(NodeProto node, MelFilterBank bank) =>
    [
        new() { Name = node.Input[0], DataType = 6, Int32Data = { bank.Bands } },
        new() { Name = node.Input[1], DataType = 6, Int32Data = { bank.Length } },
        new() { Name = node.Input[2], DataType = 6, Int32Data = { bank.Rate } },
        new() { Name = node.Input[3], DataType = 1, FloatData = { bank.Lower } },
        new() { Name = node.Input[4], DataType = 1, FloatData = { bank.Upper } }
    ];

    internal static void Source(ModelProto model, MelFilterBank bank)
    {
        var graph = model.Graph;
        graph.Node.Clear();
        graph.Initializer.Clear();
        var node = new NodeProto
        {
            OpType = "MelWeightMatrix", Input = { "bands", "length", "rate", "lower", "upper" },
            Output = { graph.Output[0].Name }
        };
        graph.Initializer.AddRange(Parameters(node, bank));
        graph.Node.Add(node);
    }

    [Theory]
    [InlineData(63, 8, 100, 6000)]
    [InlineData(16, 80, 0, 8000)]
    [InlineData(512, 40, 30, 7700)]
    public void OddSpectraAndCollapsedTrianglesMatchOriginal(int length, int bands, float low, float high)
    {
        var bank = new MelFilterBank(bands, length, 16000, low, high);
        var region = new Region([new(ScalarType.Float32, [])], [new(bank, [0])], [1], 1 << 20);
        Assert.Equal([length / 2 + 1L, bands], region.Values[1].Dimensions.ToArray());
        var model = RegionModel.Build(region, default);
        model.OpsetImport.Single().Version = 17;
        Source(model, bank);
        Assert.Equal(bank, OnnxOperations.Normalize(model.Graph.Node.Single(), 17, 0,
            sourceParameters: [.. model.Graph.Initializer]));
        byte[][] data = [new byte[4]];
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        var original = OnnxRevisionTests.RunOriginal(model, region, data, options);
        var actual = new RegionRuntime([OrtRegionBackend.Cpu(1)]).Execute(region, data, default, default);
        SpatialNormTests.Compare("MelWeightMatrix", original, Assert.Single(actual.Tensors));
    }

    [Fact]
    public void CalibrationExercisesTwoDistinctBanksAgainstTheOriginalKernel()
    {
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        long previous = 0;
        foreach (int side in new[] { 8, 128 })
        {
            var probe = new CalibrationProbe(new(OperationKind.MelWeightMatrix, ScalarType.Float32, ScalarType.Float32), side);
            var region = probe.Program;
            long work = RegionWork.Estimate(region);
            Assert.True(work > previous);
            previous = work;
            var model = RegionModel.Build(region, default);
            model.OpsetImport.Single().Version = 17;
            Source(model, Assert.IsType<MelFilterBank>(region.Steps[0].Operation));
            var (data, expected) = probe.Data(0);
            var original = OnnxRevisionTests.RunOriginal(model, region, data, options);
            SpatialNormTests.Compare("MelWeightMatrix", expected, original);
        }
    }

    [Fact]
    public void RejectsUnresolvedOrOutOfRangeParameters()
    {
        var op = new MelFilterBank(8, 63, 16000, 100, 6000);
        var node = new NodeProto
        {
            OpType = "MelWeightMatrix", Input = { "bands", "length", "rate", "low", "high" }, Output = { "y" }
        };
        var args = Parameters(node, op);
        Assert.Null(OnnxOperations.Normalize(node, 17, 0));
        Assert.Null(OnnxOperations.Normalize(node, 17, 0, sourceParameters: args[..4]));
        foreach (float frequency in new[] { float.NaN, float.PositiveInfinity, 0, 100, 8000, 9000 })
        {
            args[4].FloatData[0] = frequency;
            Assert.Null(OnnxOperations.Normalize(node, 17, 0, sourceParameters: args));
        }
        args = Parameters(node, op);
        args[1].Dims.Add(1);
        Assert.Null(OnnxOperations.Normalize(node, 17, 0, sourceParameters: args));
        args = Parameters(node, op);
        args[2].Int32Data[0] = 0;
        Assert.Null(OnnxOperations.Normalize(node, 17, 0, sourceParameters: args));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MelFilterBank(1 << 20, 64, 8000, 0, 3000));
    }
}
