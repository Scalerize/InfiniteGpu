using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;
using Xunit.Abstractions;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class MembershipTests(ITestOutputHelper log)
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void TokenMembershipPreservesFullWidthAndInputShape(bool wide, bool invert)
    {
        const long id = 1L << 55;
        var type = wide ? ScalarType.Int64 : ScalarType.Float32;
        var x = new TensorSpec(type, [2, 3]);
        var set = new TensorSpec(type, [2, 2]);
        var schema = AtenOperations.Resolve("isin", "Tensor_Tensor")!;
        var op = Assert.IsType<SetMembership>(AtenOperations.Bind(schema, [x, set], new(new AtenFlag("invert", invert))));
        int source = x.Bytes + set.Bytes;
        long bytes = 2L * source + 6 + 24 * 5 + 6 * (invert ? 6 : 5) + 6 * sizeof(long);
        Region Build(long budget) => new([x, set], [new(op, [0, 1])], [2], budget);
        var program = Build(bytes);
        Assert.Equal(bytes, program.TensorBytes);
        Assert.Equal(24 * 3 + (invert ? 12 : 6), RegionWork.Estimate(program));
        Assert.Throws<InvalidDataException>(() => Build(bytes - 1));
        Assert.Equal(new long[] { 2, 3 }, program.Values[^1].Dimensions);
        Assert.Equal(ScalarType.Bool, program.Values[^1].Type);
        var graph = RegionModel.Compile(program, default);
        PortableRoundTrip.Check(program, graph);
        Assert.Throws<InvalidDataException>(() => PortableRegionGraph.Read(graph, default));
        byte[][] data = wide
            ? [Longs([id, id + 1, long.MaxValue, long.MinValue, 0, id]), Longs([id, id, long.MinValue, 0])]
            : [Floats([3, float.NaN, 4, -0f, float.PositiveInfinity, 3]), Floats([float.NaN, 3, 0, float.PositiveInfinity])];
        byte[] answer = invert ? [0, 1, 1, 0, 0, 0] : [1, 0, 0, 1, 1, 1];
        var result = new RegionRuntime([OrtRegionBackend.Cpu(1)]).Execute(program, data, default, default);
        Assert.Equal(answer, Assert.Single(result.Tensors));
        StrictGpuOracle.VerifyIfRequested(log, program, data, [answer]);
    }

    [Fact]
    public void RejectsImplicitConversionsExcessiveProductsAndUnsupportedUniquenessAssumptions()
    {
        var f = new TensorSpec(ScalarType.Float32, [2]);
        var i = new TensorSpec(ScalarType.Int64, [2]);
        var b = new TensorSpec(ScalarType.Bool, [2]);
        var large = new TensorSpec(ScalarType.Float32, [1 << 15]);
        var op = new SetMembership();
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(op, [f, i]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(op, [b, b]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(op, [large, large]));
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(AtenOperations.Resolve("isin", "Tensor_Tensor")!,
            [f, f], new(new AtenFlag("assume_unique", true))));
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(AtenOperations.Resolve("isin", "Tensor_Scalar")!,
            [i], new(new AtenNumber("test_element", 1.5))));
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(AtenOperations.Resolve("isin", "Scalar_Tensor")!,
            [f], new(new AtenInteger("element", 1L << 55))));
    }

    private static byte[] Floats(float[] data) => MemoryMarshal.AsBytes(data.AsSpan()).ToArray();
    private static byte[] Longs(long[] data) => MemoryMarshal.AsBytes(data.AsSpan()).ToArray();
}
