using System.Runtime.InteropServices;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class TensorTilingTests
{
    private static readonly RegionRuntime Cpu = new([OrtRegionBackend.Cpu(1)]);
    private static readonly TensorSpec Matrix = new(ScalarType.Float32, [2, 3]);

    [Theory]
    [InlineData(7, false)]
    [InlineData(12, true)]
    [InlineData(13, false)]
    [InlineData(25, true)]
    public void WholeBlocksWrapForBothImports(int opset, bool raw)
    {
        var node = new NodeProto { OpType = "Tile", Input = { "data", "counts" }, Output = { "out" } };
        var counts = new TensorProto { Name = "counts", Dims = { 2 }, DataType = (int)ScalarType.Int64 };
        if (raw) counts.RawData = ByteString.CopyFrom(MemoryMarshal.AsBytes(new long[] { 2, 3 }.AsSpan()));
        else counts.Int64Data.AddRange([2, 3]);
        var tile = Assert.IsType<TensorTiling>(OnnxOperations.Normalize(node, opset, 2, counts));
        foreach (var name in new[] { "repeat", "tile" })
        {
            var op = AtenOperations.Bind(AtenOperations.Resolve(name, "")!, [Matrix],
                new(new AtenIntegers(name == "repeat" ? "repeats" : "dims", [2, 3])));
            Assert.Equal(tile.Copies.ToArray(), Assert.IsType<TensorTiling>(op).Copies.ToArray());
        }
        Check(tile, [4, 9], i => i / 9 % 2 * 3 + i % 3);
    }

    [Fact]
    public void TorchCanPromoteRankOrPadLeadingRepeatCounts()
    {
        var schema = AtenOperations.Resolve("tile", "")!;
        var shortForm = AtenOperations.Bind(schema, [Matrix], new(new AtenIntegers("dims", [2])));
        Check(shortForm, [2, 6], i => i / 6 * 3 + i % 3);
        var promoted = AtenOperations.Bind(schema, [Matrix], new(new AtenIntegers("dims", [3, 1, 2])));
        Check(promoted, [3, 2, 6], i => i / 6 % 2 * 3 + i % 3);
        var repeat = AtenOperations.Resolve("repeat", "")!;
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(repeat, [Matrix], new(new AtenIntegers("repeats", [2]))));
    }

    [Fact]
    public void InterleavedGroupsRespectTheAxisAndTheAnnouncedSize()
    {
        var schema = AtenOperations.Resolve("repeat_interleave", "self_int")!;
        var count = new AtenInteger("repeats", 2);
        var rows = AtenOperations.Bind(schema, [Matrix], new(count, new AtenInteger("dim", 0), new AtenInteger("output_size", 4)));
        Check(rows, [4, 3], i => i / 6 * 3 + i % 3);
        var columns = AtenOperations.Bind(schema, [Matrix], new(count, new AtenInteger("dim", -1)));
        Check(columns, [2, 6], i => i / 2);
        var flat = AtenOperations.Bind(schema, [Matrix], new(count, new AtenNone("dim")));
        Check(flat, [12], i => i / 2);
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(schema, [Matrix], new(count, new AtenInteger("output_size", 6))));
    }

    [Fact]
    public void AllSupportedElementWidthsRoundTripAndWorkspaceIsCharged()
    {
        foreach (var key in ProbeKind.All().Where(p => p.Operation is OperationKind.Tile or OperationKind.RepeatInterleave))
        {
            var probe = new CalibrationProbe(key, 8);
            var (data, expected) = probe.Data(1);
            Assert.Equal(expected, Cpu.Execute(probe.Program, data, default, default).Tensors.Single());
        }
        var interleave = new TensorTiling(3, 0);
        var program = new Region([Matrix], [new(interleave, [0])], [1], 2048);
        Assert.Equal(24L + 72 + 24 + 72 + 8 * sizeof(long), program.TensorBytes);
        Assert.Throws<InvalidDataException>(() => new Region([Matrix], [new(interleave, [0])], [1], program.TensorBytes - 1));
    }

    [Fact]
    public void MalformedStaticCountsStayOutOfTheCommonGraph()
    {
        var node = new NodeProto { OpType = "Tile", Input = { "data", "counts" }, Output = { "out" } };
        var vector = new TensorProto { Name = "counts", Dims = { 2 }, DataType = 7, Int64Data = { 1, 2 } };
        Assert.Null(OnnxOperations.Normalize(node, 13, 2));
        Assert.Null(OnnxOperations.Normalize(node, 13, 1, vector));
        vector.Int64Data[0] = 0;
        Assert.Null(OnnxOperations.Normalize(node, 13, 2, vector));
        vector.Int64Data[0] = 1;
        vector.RawData = ByteString.CopyFrom(new byte[16]);
        Assert.Null(OnnxOperations.Normalize(node, 13, 2, vector));
        vector.RawData = ByteString.Empty;
        vector.Name = "unrelated";
        Assert.Null(OnnxOperations.Normalize(node, 13, 2, vector));
        Assert.Throws<InvalidDataException>(() => new TensorTiling([int.MaxValue, 1]).OutputShape([2, 3]));
        Assert.Throws<InvalidDataException>(() => new TensorTiling(2, 2).OutputShape([2, 3]));
    }

    private static void Check(PortableOperation operation, long[] shape, Func<int, int> index)
    {
        float[] input = [1, -0f, 4, -2, float.NaN, 6];
        var program = new Region([Matrix], [new(operation, [0])], [1], 4096);
        Assert.Equal(shape, program.Values[^1].Dimensions.ToArray());
        var bytes = MemoryMarshal.AsBytes(input.AsSpan()).ToArray();
        var output = Cpu.Execute(program, [bytes], default, default).Tensors.Single();
        var expected = Enumerable.Range(0, output.Length / 4).Select(i => input[index(i)]).ToArray();
        Assert.Equal(MemoryMarshal.AsBytes(expected.AsSpan()).ToArray(), output);
    }
}
