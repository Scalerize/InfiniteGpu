using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using InfiniteGPU.Runtime.OnnxRuntime;
using Onnx;
using Xunit;
using Xunit.Abstractions;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class SequencePaddingTests(ITestOutputHelper log)
{
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, false, false)]
    public void BatchRaggedFeaturesAndWideTokenIdsWithoutNarrowing(bool wide, bool first, bool left)
    {
        var type = wide ? ScalarType.Int64 : ScalarType.Float32;
        TensorSpec[] inputs = [new(type, [3]), new(type, [1])];
        var schema = AtenOperations.Resolve("pad_sequence", "")!;
        var args = new AtenArguments(new AtenFlag("batch_first", first), new AtenNumber("padding_value", -1),
            new AtenText("padding_side", left ? "left" : "right"));
        var op = Assert.IsType<SequencePadding>(AtenOperations.Bind(schema, inputs, args));
        Region Build(long budget) => new(inputs, [new(op, [0, 1])], [2], budget);
        int limit = 20 * (wide ? sizeof(long) : sizeof(float)) + (first ? 24 : 32);
        var region = Build(limit);
        Assert.Equal(limit, region.TensorBytes);
        Assert.Throws<InvalidDataException>(() => Build(limit - 1));
        Assert.Equal(15, RegionWork.Estimate(region));
        Assert.True(region.Values[2].Matches(new(type, first ? [2, 3] : [3, 2])));
        var graph = RegionModel.Compile(region, default);
        PortableRoundTrip.Check(region, graph);
        Assert.Single(ModelProto.Parser.ParseFrom(graph).Graph.Node, node => node.OpType == "Pad");
        byte[][] data = [Bytes(1, 2, 3), Bytes(4)];
        byte[] expected = first
            ? left ? Bytes(1, 2, 3, -1, -1, 4) : Bytes(1, 2, 3, 4, -1, -1)
            : left ? Bytes(1, -1, 2, -1, 3, 4) : Bytes(1, 4, 2, -1, 3, -1);
        var result = new RegionRuntime([OrtRegionBackend.Cpu(1)]).Execute(region, data, default, default).Tensors;
        Assert.Equal(expected, Assert.Single(result));
        StrictGpuOracle.VerifyIfRequested(log, region, data, [expected]);

        byte[] Bytes(params long[] tokens) => wide
            ? MemoryMarshal.AsBytes(tokens.Select(t => t < 0 ? t : t + (1L << 55)).ToArray().AsSpan()).ToArray()
            : MemoryMarshal.AsBytes(tokens.Select(t => (float)t).ToArray().AsSpan()).ToArray();
    }

    [Fact]
    public void RejectsMismatchedTypesTrailingShapesScalarsAndUnknownSides()
    {
        var x = new TensorSpec(ScalarType.Float32, [2, 3]);
        var ids = new TensorSpec(ScalarType.Int64, [2, 3]);
        var schema = AtenOperations.Resolve("pad_sequence", "")!;
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(schema, [x, ids], new()));
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(schema, [x, new(ScalarType.Float32, [1, 2])], new()));
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(schema, [new(ScalarType.Float32, [])], new()));
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(schema, [x], new(new AtenText("padding_side", "both"))));
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(schema, [ids], new(new AtenNumber("padding_value", .5))));
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(schema, Enumerable.Repeat(x, 65).ToArray(), new()));
        var op = AtenOperations.Bind(schema, [x, x], new());
        var region = new Region([x], [new(op, [0, 0])], [1], 4096);
        Assert.DoesNotContain(ModelProto.Parser.ParseFrom(RegionModel.Compile(region, default)).Graph.Node, n => n.OpType == "Pad");
    }
}
