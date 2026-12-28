using System.Runtime.InteropServices;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;
using Attr = Onnx.AttributeProto.Types.AttributeType;

namespace InfiniteGPU.RuntimeTests;

public sealed class RankedSelectionTests
{
    private static readonly RegionRuntime Cpu = new([OrtRegionBackend.Cpu(1)]);
    private static readonly TensorSpec Matrix = new(ScalarType.Float32, [2, 4]);
    private static readonly float[] Sample = [2, -3, 5, 5, 0, -0f, 4, -4];

    [Theory]
    [InlineData(7)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(18)]
    [InlineData(24)]
    public void OnnxTwoOutputVersionsAgreeWithNativeExecution(int opset)
    {
        foreach (bool largest in opset < 11 ? [true] : new[] { false, true })
        foreach (bool sorted in opset < 11 ? [true] : new[] { false, true })
        {
            var node = new NodeProto { OpType = "TopK", Input = { "t0" }, Output = { "t1", "t2" } };
            var parameter = new TensorProto
            {
                Name = "k", DataType = (int)ScalarType.Int64, Dims = { 1 },
                RawData = ByteString.CopyFrom(BitConverter.GetBytes(2L))
            };
            if (opset < 10) node.Attribute.Add(Int("k", 2));
            else node.Input.Add("k");
            if (opset >= 11)
            {
                node.Attribute.Add(Int("axis", -1));
                node.Attribute.Add(Int("largest", largest ? 1 : 0));
                node.Attribute.Add(Int("sorted", sorted ? 1 : 0));
            }
            var op = Assert.IsType<RankedSelection>(OnnxOperations.Normalize(node, opset, 2, opset < 10 ? null : parameter));
            Assert.Equal(new RankedSelection(-1, 2, largest, sorted), op);
            var pair = Pair(op);
            var generated = ModelProto.Parser.ParseFrom(RegionModel.Compile(pair, default));
            var top = Assert.Single(generated.Graph.Node);
            Assert.Equal("TopK", top.OpType);
            Assert.Equal(new[] { "t1", "t2" }, top.Output.ToArray());
            generated.OpsetImport[0].Version = opset;
            generated.Graph.Node[0] = node;
            generated.Graph.Initializer.Clear();
            if (opset >= 10) generated.Graph.Initializer.Add(parameter);
            using var options = new SessionOptions { InterOpNumThreads = 1, IntraOpNumThreads = 1 };
            using var session = new InferenceSession(generated.ToByteArray(), options);
            using var reference = session.Run([NamedOnnxValue.CreateFromTensor("t0", new DenseTensor<float>(Sample, [2, 4]))]);
            var actual = Cpu.Execute(pair, [Bytes(Sample)], default, default).Tensors;
            var values = MemoryMarshal.Cast<byte, float>(actual[0]);
            var indices = MemoryMarshal.Cast<byte, long>(actual[1]);
            Assert.Equal(reference.First().AsTensor<float>().ToArray(), values.ToArray());
            Assert.Equal(reference.Last().AsTensor<long>().ToArray(), indices.ToArray());
            for (int j = 0; j < indices.Length; j++)
                Assert.Equal(BitConverter.SingleToInt32Bits(Sample[j / 2 * 4 + indices[j]]), BitConverter.SingleToInt32Bits(values[j]));
            if (sorted) Assert.Equal(largest ? new long[] { 2, 3, 2, 0 } : [1, 0, 3, 0], indices.ToArray());
        }
    }

    [Theory]
    [InlineData("sort", "stable")]
    [InlineData("sort", "")]
    [InlineData("topk", "")]
    [InlineData("argsort", "stable")]
    [InlineData("argsort", "")]
    public void TorchKeepsNanDistinctFromInfinityAndPreservesOriginalValues(string name, string overload)
    {
        var schema = AtenOperations.Resolve(name, overload)!;
        float[] numbers = [float.PositiveInfinity, float.NaN, float.MaxValue, float.PositiveInfinity, -0f, 0f, 1, -1];
        foreach (bool descending in new[] { true, false })
        {
            List<AtenArgument> args = [new AtenFlag(name == "topk" ? "largest" : "descending", descending)];
            if (name == "topk") args.Add(new AtenInteger("k", 4));
            if (overload == "stable") args.Add(new AtenFlag("stable", true));
            var attributes = new AtenArguments(args.ToArray());
            var op = Assert.IsType<RankedSelection>(AtenOperations.BindCall(schema, [Matrix], attributes).Operation);
            var region = name == "argsort" ? new Region([Matrix], [new(op, [0])], [1], 4096) : Pair(op);
            var compiled = ModelProto.Parser.ParseFrom(RegionModel.Compile(region, default));
            Assert.Single(compiled.Graph.Node, n => n.OpType == "TopK");
            var result = Cpu.Execute(region, [Bytes(numbers)], default, default).Tensors;
            long[] indices = descending ? [1, 0, 3, 2, 2, 0, 1, 3] : [2, 0, 3, 1, 3, 0, 1, 2];
            Assert.Equal(indices, MemoryMarshal.Cast<byte, long>(result[^1]).ToArray());
            Assert.Equal(op.Indices ? ScalarType.Int64 : ScalarType.Float32, region.Values[1].Type);
            if (op.Indices) continue;
            var second = AtenOperations.BindCall(schema, [Matrix], attributes, output: 1);
            Assert.Equal(op.IndexResult(), second.Operation);
            var expected = indices.Select((j, i) => numbers[i / 4 * 4 + j]).ToArray();
            Assert.Equal(Bytes(expected), result[0]);
        }
    }

    [Fact]
    public void PlacementKeepsPairedOutputsTogetherAndBudgetsBoth()
    {
        var op = new RankedSelection(1, 2, sorted: false, nanHigh: true);
        var pair = Pair(op);
        var planner = new RegionPlanner([new(OrtRegionBackend.Cpu(1), 4096,
            part => new RegionCost(part.Steps.Length == 1 ? 1 : 100, 0, 0, 0, 0, 0))]);
        var result = planner.Execute(pair, [Bytes(Sample)], default, default);
        Assert.Equal(2, Assert.Single(result.Placements).StepCount);
        Assert.Equal(2, result.Tensors.Length);
        var one = new Region([Matrix], [new(op, [0])], [1], 4096);
        Assert.Equal(pair.TensorBytes, one.TensorBytes);
        Assert.Equal(RegionWork.Estimate(pair), RegionWork.Estimate(one));
        Assert.Throws<InvalidDataException>(() => new Region([Matrix], pair.Steps, [1, 2], pair.TensorBytes - 1));
    }

    [Fact]
    public void RejectsUnresolvedOrMalformedKAndOutOfRangeSelections()
    {
        var node = new NodeProto { OpType = "TopK", Input = { "x", "k" }, Output = { "y", "indices" } };
        var k = new TensorProto { Name = "k", DataType = (int)ScalarType.Int64, Dims = { 1 }, Int64Data = { 1 } };
        Assert.Null(OnnxOperations.Normalize(node, 18, 2));
        Assert.Null(OnnxOperations.Normalize(node, 9, 2, k));
        node.Attribute.Add(Int("largest", 1));
        Assert.Null(OnnxOperations.Normalize(node, 10, 2, k));
        node.Attribute.Clear();
        foreach (var invalid in new[] { Int("axis", -3), Int("largest", 2), Int("sorted", -1) })
        {
            node.Attribute.Add(invalid);
            Assert.Null(OnnxOperations.Normalize(node, 18, 2, k));
            node.Attribute.Clear();
        }
        k.Int64Data[0] = -1;
        Assert.Null(OnnxOperations.Normalize(node, 18, 2, k));
        k.Int64Data[0] = 2;
        k.RawData = ByteString.CopyFrom(BitConverter.GetBytes(1L));
        Assert.Null(OnnxOperations.Normalize(node, 18, 2, k));
        k.RawData = ByteString.Empty;
        node.Output[1] = "y";
        Assert.Null(OnnxOperations.Normalize(node, 18, 2, k));
        Assert.Throws<InvalidDataException>(() => Pair(new RankedSelection(-1, 5)));
        var schema = AtenOperations.Resolve("topk", "")!;
        Assert.Throws<InvalidDataException>(() => AtenOperations.BindCall(schema, [Matrix],
            new(new AtenInteger("k", 1)), output: 2));
    }

    private static Region Pair(RankedSelection op) => new([Matrix],
        [new(op, [0]), new(op.IndexResult(), [0])], [1, 2], 4096);
    private static byte[] Bytes(float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    private static AttributeProto Int(string name, long value) => new() { Name = name, I = value, Type = Attr.Int };
}
