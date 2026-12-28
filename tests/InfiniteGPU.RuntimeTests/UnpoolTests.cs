using System.Runtime.InteropServices;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.Onnx.Graph;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using Xunit.Abstractions;
using AttributeType = Onnx.AttributeProto.Types.AttributeType;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class UnpoolTests(ITestOutputHelper log)
{
    private static readonly RegionRuntime Cpu = new([OrtRegionBackend.Cpu(1)]);
    private static readonly TensorSpec Data = new(ScalarType.Float32, [1, 2, 1, 2]);
    private static readonly TensorSpec Positions = new(ScalarType.Int64, [1, 2, 1, 2]);
    private static readonly MaxUnpooling Local = new([1, 4]);
    private static readonly MaxUnpooling Global = new(new Pooling(OperationKind.MaxPool, [1, 2], [1, 2], [], []));
    private static byte[] Raw<T>(params T[] data) where T : struct => MemoryMarshal.AsBytes(data.AsSpan()).ToArray();

    [Theory]
    [InlineData(9, 2)]
    [InlineData(9, 3)]
    [InlineData(11, 2)]
    [InlineData(11, 3)]
    [InlineData(22, 2)]
    [InlineData(22, 3)]
    public void OriginalModelMatchesTheCheckedRegionForMultipleBatchesAndAsymmetricPads(int version, int rank)
    {
        long[] shape = rank == 2 ? [2, 2, 1, 2] : [2, 2, 1, 1, 2];
        long[] kernel = rank == 2 ? [2, 3] : [1, 2, 3];
        long[] strides = rank == 2 ? [2, 2] : [1, 2, 2];
        long[] pads = rank == 2 ? [1, 0, 0, 1] : [0, 1, 0, 0, 0, 1];
        var op = new MaxUnpooling(new Pooling(OperationKind.MaxPool, kernel, strides, pads, []));
        Region source = new([new(ScalarType.Float32, shape), new(ScalarType.Int64, shape)],
            [new(op, [0, 1])], [2], 4096);
        long[] target = [.. shape[..^1], 4];
        Assert.Equal(target, source.Values[2].Dimensions.ToArray());
        byte[][] inputs = [Raw(1f, 2, -3, -4, 5, 6, 7, -8), Raw(1L, 3, 4, 6, 9, 10, 12, 15)];
        var expected = Raw(0f, 1, 0, 2, -3, 0, -4, 0, 0, 5, 6, 0, 7, 0, 0, -8);
        var model = ModelProto.Parser.ParseFrom(RegionModel.Compile(source, default));
        model.OpsetImport.Single().Version = version;
        model.Graph.Initializer.Clear();
        model.Graph.Node.Clear();
        var node = new NodeProto
        {
            OpType = "MaxUnpool", Input = { RegionModel.Name(0), RegionModel.Name(1) },
            Output = { model.Graph.Output[0].Name },
            Attribute =
            {
                new AttributeProto { Name = "kernel_shape", Type = AttributeType.Ints, Ints = { kernel } },
                new AttributeProto { Name = "strides", Type = AttributeType.Ints, Ints = { strides } },
                new AttributeProto { Name = "pads", Type = AttributeType.Ints, Ints = { pads } }
            }
        };
        model.Graph.Node.Add(node);
        var graph = new OnnxGraph(model, new Dictionary<string, TensorLayout>(), new(null), default);
        var bound = Assert.IsType<RegionBinding>(RegionBinding.TryBind(graph, 4096, default));
        Assert.True(Assert.IsType<MaxUnpooling>(Assert.Single(bound.Program.Steps).Operation).GlobalIndices);
        Assert.True(source.Values[2].Matches(bound.Program.Values[2]));
        using var options = new SessionOptions { InterOpNumThreads = 1, IntraOpNumThreads = 1 };
        Assert.Equal(expected, OnnxRevisionTests.RunOriginal(model, source, inputs, options));
        Assert.Equal(expected, Assert.Single(Cpu.Execute(bound.Program, inputs, default, default).Tensors));
        StrictGpuOracle.VerifyIfRequested(log, bound.Program, inputs, [expected]);
        node.Input.Add("extent");
        Assert.Null(OnnxOperations.Normalize(node, version, shape.Length));
        node.Input.RemoveAt(2);
        node.Attribute[^1].Ints.RemoveAt(1);
        Assert.Null(OnnxOperations.Normalize(node, version, shape.Length));
    }

    [Fact]
    public void LocalIndicesRestartPerChannelAndTheOccupancyBitmapCountsAgainstTheBudget()
    {
        Region region = new([Data, Positions], [new(Local, [0, 1])], [2], 4096);
        byte[][] inputs = [Raw(-2f, 4, 3, -1), Raw(1L, 3, 0, 3)];
        byte[] expected = Raw(0f, -2, 0, 4, 3, 0, 0, -1);
        Assert.Equal(expected, Assert.Single(Cpu.Execute(region, inputs, default, default).Tensors));
        StrictGpuOracle.VerifyIfRequested(log, region, inputs, [expected]);
        var layout = new UnpoolLayout(Local, Data, Positions);
        Assert.Equal(176, layout.Workspace);
        Assert.Equal(1, layout.OccupancyBytes);
        Assert.Equal(257, region.TensorBytes);
        Assert.Equal(16, RegionWork.Estimate(region));
        Assert.Throws<InvalidDataException>(() => new Region([Data, Positions], region.Steps, [2], 256));
    }

    [Fact]
    public void RejectsUntrustedNegativeDuplicateAndCrossChannelCoordinatesBeforeNativeAccess()
    {
        Assert.Throws<InvalidDataException>(() => new UnpoolLayout(Local, Data, Data));
        Assert.Throws<InvalidDataException>(() =>
            new UnpoolLayout(Local, Data, new(ScalarType.Int64, [1, 2, 2, 1])));
        Assert.Throws<NotSupportedException>(() => new UnpoolLayout(new([1, 1]), Data, Positions));
        foreach (var op in new[] { Local, Global })
        {
            Region region = new([Data, Positions], [new(op, [0, 1])], [2], 4096);
            long offset = op.GlobalIndices ? 4 : 0;
            foreach (var positions in new[] { Raw(-1L, 1, offset, offset + 1), Raw(0L, 4, offset, offset + 1),
                         Raw(0L, 1, offset + 2, offset + 2), Raw(0L, 1, offset, long.MaxValue), Raw(0L, 1) })
                Assert.Throws<InvalidDataException>(() => region.ValidateIndexedInputs([new byte[16], positions], default));
            Assert.Throws<OperationCanceledException>(() =>
                region.ValidateIndexedInputs([new byte[16], Raw(0L, 1, offset, offset + 1)], new(true)));
        }
    }

    [Fact]
    public void InternalIndicesRequireDisjointPoolWindowsWithTheCorrectSourceShape()
    {
        static Region Compose(int width, IndexedPooling indices, MaxUnpooling output) =>
            new([Data, new(ScalarType.Float32, [1, 2, 1, width])],
                [new(indices, [1]), new(output, [0, 2])], [3], 4096);
        var fixedWindows = new IndexedPooling(Global.Windows!, true);
        var adaptive = new IndexedPooling([1, 2], true);
        foreach (var generator in new[] { fixedWindows, adaptive })
        {
            var region = Compose(4, generator, Local);
            byte[][] inputs = [Raw(-2f, 4, 3, -1), Raw(1f, 2, 4, 5, 4, 1, -3, -2)];
            Assert.Equal(Raw(0f, -2, 0, 4, 3, 0, 0, -1),
                Assert.Single(Cpu.Execute(region, inputs, default, default).Tensors));
            Assert.Throws<NotSupportedException>(() => Compose(4, generator, Global));
            Assert.Throws<NotSupportedException>(() => Compose(4, generator, new([1, 6])));
        }
        var overlapping = new IndexedPooling(new Pooling(OperationKind.MaxPool, [1, 3], [1, 1], [], []), true);
        Assert.Throws<NotSupportedException>(() => Compose(4, overlapping, Local));
        Assert.Throws<NotSupportedException>(() => Compose(3, adaptive, new([1, 3])));
    }
}
