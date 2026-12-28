using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Onnx;
using Xunit;
using Xunit.Abstractions;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class IndexedPoolTests(ITestOutputHelper log)
{
    private static readonly TensorSpec Matrix = new(ScalarType.Float32, [1, 1, 3, 3]);
    private static readonly RegionRuntime Cpu = new([OrtRegionBackend.Cpu(1)]);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AdjacentValueAndIndexReuseTheBoundedTable(bool adaptive)
    {
        IndexedPooling Pick(bool index) => adaptive ? new([2, 2], index)
            : new(new Pooling(OperationKind.MaxPool, [2, 2], [], [], []), index);
        Region pair = new([Matrix], [new(Pick(false), [0]), new(Pick(true), [0])], [1, 2], 4096);
        Assert.True(pair.SharesIndexedPool(1));
        var layout = new IndexedPoolLayout(Pick(false), Matrix, paired: true);
        Assert.Equal(680, layout.Workspace);
        Assert.Equal(764, pair.TensorBytes);
        Assert.Equal(112, RegionWork.Estimate(pair));
        Assert.Throws<InvalidDataException>(() => new Region([Matrix], pair.Steps, [1, 2], pair.TensorBytes - 1));
        var graph = ModelProto.Parser.ParseFrom(RegionModel.Compile(pair, default)).Graph;
        Assert.Single(graph.Node, n => n.OpType == "Gather");
        float[] data = [5, 4, 0, 5, 3, 6, 9, 7, 6];
        byte[][] input = [MemoryMarshal.AsBytes(data.AsSpan()).ToArray()];
        var actual = Cpu.Execute(pair, input, default, default).Tensors;
        Assert.Equal(new float[] { 5, 6, 9, 7 }, MemoryMarshal.Cast<byte, float>(actual[0]).ToArray());
        Assert.Equal(new long[] { 0, 5, 6, 7 }, MemoryMarshal.Cast<byte, long>(actual[1]).ToArray());
        for (int i = 0; i < 2; ++i)
        {
            var single = new Region([Matrix], [pair.Steps[i]], [1], 4096);
            Assert.Equal(actual[i], Assert.Single(Cpu.Execute(single, input, default, default).Tensors));
            StrictGpuOracle.VerifyIfRequested(log, single, input, [actual[i]]);
        }
    }

    [Fact]
    public void RepeatedNaNAndFiniteTiesKeepTheSourceCoordinatesAndZeroSign()
    {
        TensorSpec plane = new(ScalarType.Float32, [2, 5]);
        Region pair = new([plane], [new(new IndexedPooling([3], false), [0]),
            new(new IndexedPooling([3], true), [0])], [1, 2], 4096);
        float[] data = [float.NaN, float.NaN, 5, 4, 3, -0f, 0f, 0f, 1f, 1f];
        var actual = Cpu.Execute(pair, [MemoryMarshal.AsBytes(data.AsSpan()).ToArray()], default, default).Tensors;
        Assert.Equal(new long[] { 1, 1, 3, 0, 3, 3 }, MemoryMarshal.Cast<byte, long>(actual[1]).ToArray());
        Assert.Equal(BitConverter.GetBytes(-0f), actual[0][12..16]);
        Assert.True(float.IsNaN(BitConverter.ToSingle(actual[0])));
    }

    [Fact]
    public void DifferentWindowsNeverShareAndAnInvalidProjectionStopsBeforeAllocation()
    {
        var op = new IndexedPooling([2, 2], false);
        var other = new IndexedPooling([2, 1], true);
        Region pair = new([Matrix], [new(op, [0]), new(other, [0])], [1, 2], 4096);
        Assert.False(pair.SharesIndexedPool(1));
        Assert.Throws<InvalidDataException>(() => new IndexedPooling([2, 0], false));
        Assert.Throws<InvalidDataException>(() => new IndexedPoolLayout(other, Matrix, paired: true));
        Assert.Throws<InvalidDataException>(() => new IndexedPoolLayout(op, new(ScalarType.Float32, [3, 3])));
        Assert.Throws<NotSupportedException>(() => new IndexedPoolLayout(op, new(ScalarType.Float32, [1, 1, 512, 512])));
        Assert.Throws<OperationCanceledException>(() => new IndexedPoolLayout(op, Matrix).Coordinates(new(true)));
        var schema = AtenOperations.Resolve("max_pool2d_with_indices", "")!;
        Assert.Throws<NotSupportedException>(() => AtenOperations.BindCall(schema, [Matrix],
            new(new AtenIntegers("kernel_size", [2, 2]), new AtenFlag("ceil_mode", true))));
        Assert.Throws<InvalidDataException>(() => AtenOperations.BindCall(schema, [Matrix],
            new(new AtenIntegers("kernel_size", [2, 2]), new AtenIntegers("padding", [1, 2]))));
    }
}
