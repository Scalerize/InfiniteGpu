using System.Runtime.InteropServices;
using Google.Protobuf;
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
using AttributeType = Onnx.AttributeProto.Types.AttributeType;

namespace InfiniteGPU.RuntimeTests;

public sealed class ChannelRearrangementTests(ITestOutputHelper log)
{
    [Theory]
    [InlineData(BlockOrder.Dcr)]
    [InlineData(BlockOrder.Crd)]
    public void SpatialOrderIsPreservedAcrossBatchesAndAnUnevenGrid(BlockOrder order)
    {
        var packed = new TensorSpec(ScalarType.Float32, [2, 18, 3, 5]);
        var pixels = new TensorSpec(ScalarType.Float32, [2, 2, 9, 15]);
        var unpack = Assert.IsType<ChannelRearrangement>(Normalize("DepthToSpace", 3, 13,
            order == BlockOrder.Crd ? "CRD" : "DCR"));
        var pack = new ChannelRearrangement(OperationKind.SpaceToDepth, 3, order);
        Assert.Equal(order, unpack.Order);
        if (order == BlockOrder.Crd)
        {
            Assert.Equal(unpack, Bind("pixel_shuffle", packed, "upscale_factor", 3));
            Assert.Equal(pack, Bind("pixel_unshuffle", pixels, "downscale_factor", 3));
        }
        else
        {
            Assert.Equal(pack, Normalize("SpaceToDepth", 3, 7));
            Assert.Equal(unpack, Normalize("DepthToSpace", 3, 7));
        }
        float[] x = [.. Enumerable.Range(0, 540).Select(i => (i - 37) * .125f)];
        var expected = new float[x.Length];
        for (int n = 0; n < 2; ++n)
            for (int c = 0; c < 2; ++c)
                for (int h = 0; h < 9; ++h)
                    for (int w = 0; w < 15; ++w)
                    {
                        int offset = h % 3 * 3 + w % 3;
                        int channel = order == BlockOrder.Crd ? c * 9 + offset : offset * 2 + c;
                        expected[((n * 2 + c) * 9 + h) * 15 + w] = x[((n * 18 + channel) * 3 + h / 3) * 5 + w / 3];
                    }
        Verify(unpack, packed, pixels, x, expected);
        Verify(pack, pixels, packed, expected, x);
    }

    [Fact]
    public void UnequalGroupAndChannelCountsChangeTheOrder()
    {
        var input = new TensorSpec(ScalarType.Float32, [1, 6, 2]);
        var op = Bind("channel_shuffle", input, "groups", 2);
        Assert.Equal(op, Bind("native_channel_shuffle", input, "groups", 2));
        Verify(op, input, input, [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11],
            [0, 1, 6, 7, 2, 3, 8, 9, 4, 5, 10, 11]);
    }

    [Fact]
    public void RejectUnsupportedModesRanksAndIndivisibleBlocks()
    {
        Assert.Null(Normalize("SpaceToDepth", 2, 13, "CRD"));
        Assert.Null(Normalize("DepthToSpace", 2, 10, "CRD"));
        Assert.Null(Normalize("DepthToSpace", 2, 13, "crd"));
        Assert.Null(Normalize("DepthToSpace", 0, 13));
        Assert.Null(Normalize("DepthToSpace", long.MaxValue, 13));
        Assert.Null(Normalize("DepthToSpace", 2, 13, rank: 3));
        TensorSpec x = new(ScalarType.Float32, [1, 6, 7, 8]);
        Assert.Throws<InvalidDataException>(() => Bind("pixel_shuffle", x, "upscale_factor", 2));
        Assert.Throws<InvalidDataException>(() => Bind("pixel_unshuffle", x, "downscale_factor", 2));
        Assert.Throws<InvalidDataException>(() => Bind("channel_shuffle", x, "groups", 4));
        Assert.Throws<InvalidDataException>(() => Bind("channel_shuffle", x, "groups", 0));
        Assert.Throws<InvalidDataException>(() => Bind("pixel_shuffle", x, "upscale_factor", long.MaxValue));
        Assert.Throws<InvalidDataException>(() => Bind("pixel_shuffle",
            new(ScalarType.Float32, [8, 2]), "upscale_factor", 2));
    }

    private static PortableOperation? Normalize(string name, long factor, int opset, string? mode = null, int rank = 4)
    {
        var node = new NodeProto { OpType = name, Input = { "input" }, Output = { "output" } };
        node.Attribute.Add(new AttributeProto { Type = AttributeType.Int, Name = "blocksize", I = factor });
        if (mode != null)
            node.Attribute.Add(new AttributeProto { Type = AttributeType.String, Name = "mode", S = ByteString.CopyFromUtf8(mode) });
        return OnnxOperations.Normalize(node, opset, rank);
    }

    private static PortableOperation Bind(string name, TensorSpec input, string attribute, long factor) =>
        AtenOperations.Bind(AtenOperations.Resolve(name, "")!, [input], new(new AtenInteger(attribute, factor)));

    private void Verify(PortableOperation operation, TensorSpec input, TensorSpec output, float[] values, float[] expected)
    {
        Region Build(long budget) => new([input], [new(operation, [0])], [1], budget);
        var region = Build(1 << 20);
        Assert.True(output.Matches(region.Values[^1]));
        Assert.Throws<InvalidDataException>(() => Build(region.TensorBytes - 1));
        PortableRoundTrip.Check(region, RegionModel.Compile(region, default));
        var bytes = MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
        var reference = MemoryMarshal.AsBytes(expected.AsSpan()).ToArray();
        var cpu = new RegionRuntime([OrtRegionBackend.Cpu(1)]).Execute(region, [bytes], default, default);
        Assert.Equal(reference, Assert.Single(cpu.Tensors));
        StrictGpuOracle.VerifyIfRequested(log, region, [bytes], [reference]);
    }
}
