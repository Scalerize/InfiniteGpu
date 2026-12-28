using System.Runtime.InteropServices;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Onnx;
using Xunit;
using Xunit.Abstractions;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class OrderStatisticTests(ITestOutputHelper log)
{
    private static readonly TensorSpec Matrix = new(ScalarType.Float32, [2, 4]);
    private static readonly RegionRuntime Cpu = new([OrtRegionBackend.Cpu(1)]);
    private static byte[] Raw(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    private static byte[] Coordinates(params long[] indices) => MemoryMarshal.AsBytes(indices.AsSpan()).ToArray();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PairedAndIndividualProjectionsMatchAtTiesAndNaNs(bool ignore)
    {
        var values = new OrderStatistic(-1, null, false, ignore, false);
        var indices = new OrderStatistic(-1, null, false, ignore, true);
        Region paired = new([Matrix], [new(values, [0]), new(indices, [0])], [1, 2], 4096);
        byte[][] data = [Raw(3, 0, 3, 5, 1, float.NaN, 0, float.NaN)];
        byte[][] expected = [Raw(3, ignore ? 0 : float.NaN), Coordinates(0, ignore ? 2 : 1)];
        Assert.True(paired.SharesOrder(1));
        Assert.Single(ModelProto.Parser.ParseFrom(RegionModel.Compile(paired, default)).Graph.Node,
            n => n.OpType == "TopK");
        var actual = Cpu.Execute(paired, data, default, default).Tensors;
        for (int i = 0; i < 2; ++i)
        {
            Region single = new([Matrix], [paired.Steps[i]], [1], 4096);
            Assert.Equal(expected[i], Assert.Single(Cpu.Execute(single, data, default, default).Tensors));
            Assert.Equal(expected[i], actual[i]);
        }
        Assert.Equal(858, paired.TensorBytes);
        Assert.Equal(140, RegionWork.Estimate(paired));
        Assert.Throws<InvalidDataException>(() => new Region([Matrix], paired.Steps, [1, 2], 857));
        StrictGpuOracle.VerifyIfRequested(log, paired, data, expected);
    }

    [Fact]
    public void ExplicitKUsesOneBasedRanksAndValidatesDistinctValuesWithinEachColumn()
    {
        var values = new OrderStatistic(0, 2, true, false, false);
        var indices = new OrderStatistic(0, 2, true, false, true);
        Region paired = new([Matrix], [new(values, [0]), new(indices, [0])], [1, 2], 4096);
        byte[][] data = [Raw(2, 4, 2, 7, 4, 1, 3, 5)];
        byte[][] expected = [Raw(4, 4, 3, 7), Coordinates(1, 0, 1, 0)];
        var result = Cpu.Execute(paired, data, default, default);
        Assert.Equal(new long[] { 1, 4 }, paired.Values[^1].Dimensions.ToArray());
        Assert.Equal(expected[0], result.Tensors[0]);
        Assert.Equal(expected[1], result.Tensors[1]);
        StrictGpuOracle.VerifyIfRequested(log, paired, data, expected);
        foreach (var invalid in new[] { Raw(2, 4, 2, 7, 4, 4, 3, 5), Raw(-0f, 4, 2, 7, 0, 1, 3, 5),
                     Raw(2, 4, 2, 7, 4, 1, float.NaN, 5), Raw(2, 4, 2, 7, 4, 1, 3, float.PositiveInfinity) })
            Assert.Throws<NotSupportedException>(() => paired.ValidateIndexedInputs([invalid], default));
        Assert.Throws<InvalidDataException>(() => paired.ValidateIndexedInputs([Raw(2, 4)], default));
        Assert.Throws<OperationCanceledException>(() => paired.ValidateIndexedInputs(data, new(true)));
        Assert.Throws<InvalidDataException>(() => new OrderStatistic(0, 0, true, false, true));
        Assert.Throws<InvalidDataException>(() =>
            new OrderStatisticLayout(new(-1, 5, true, false, false), Matrix));
        Assert.Throws<NotSupportedException>(() => new Region([Matrix],
            [new(new TensorOperation(OperationKind.Identity), [0]), new(values, [1])], [2], 4096));
    }
}
