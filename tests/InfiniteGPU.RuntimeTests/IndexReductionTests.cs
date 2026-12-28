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

public sealed class IndexReductionTests
{
    private static readonly RegionRuntime Cpu = new([OrtRegionBackend.Cpu(1)]);

    private static readonly float[] Sample = [2, -3, 5, 5, -1, -1, 0, -0f];

    [Theory]
    [InlineData(7)]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(13)]
    [InlineData(21)]
    public void OnnxReductionsPreserveTiesAndRank(int opset)
    {
        foreach (bool max in new[] { true, false })
        foreach (bool keep in new[] { true, false })
        foreach (bool last in opset < 12 ? new[] { false } : new[] { false, true })
        {
            var node = new NodeProto
            {
                OpType = max ? "ArgMax" : "ArgMin", Input = { "t0" }, Output = { "t1" },
                Attribute = { Int("axis", opset >= 11 ? -1 : 1), Int("keepdims", keep ? 1 : 0) }
            };
            if (opset >= 12) node.Attribute.Add(Int("select_last_index", last ? 1 : 0));
            var operation = Assert.IsType<IndexReduction>(OnnxOperations.Normalize(node, opset, 2));
            var region = Program(operation);
            var expected = max ? new long[] { last ? 3 : 2, last ? 3 : 2 } : [1, last ? 1 : 0];
            Assert.Equal(ScalarType.Int64, region.Values[^1].Type);
            Assert.Equal(keep ? new long[] { 2, 1 } : [2], region.Values[^1].Dimensions.ToArray());
            Assert.Equal(expected, Run(region, Sample));

            var original = ModelProto.Parser.ParseFrom(RegionModel.Compile(region, default));
            original.OpsetImport[0].Version = opset;
            original.Graph.Node[0] = node;
            using var options = new SessionOptions { InterOpNumThreads = 1, IntraOpNumThreads = 1 };
            using var session = new InferenceSession(original.ToByteArray(), options);
            using var native = session.Run([NamedOnnxValue.CreateFromTensor("t0", new DenseTensor<float>(Sample, [2, 4]))]);
            Assert.Equal(expected, native.Single().AsTensor<long>().ToArray());
        }
    }

    [Theory]
    [InlineData("argmax", true)]
    [InlineData("argmin", false)]
    public void AtenUsesTheFirstNaNAndCanFlattenTheInput(string name, bool maximum)
    {
        var schema = AtenOperations.Resolve(name, "")!;
        TensorSpec[] inputs = [new(ScalarType.Float32, [2, 4])];
        float limit = maximum ? float.PositiveInfinity : float.NegativeInfinity;
        float[] special = [limit, 2, float.NaN, float.NaN, -1, float.NaN, 0, limit];
        foreach (bool keep in new[] { true, false })
        {
            var op = AtenOperations.Bind(schema, inputs, new(new AtenInteger("dim", -1), new AtenFlag("keepdim", keep)));
            var region = Program(op);
            Assert.Equal(new long[] { 2, 1 }, Run(region, special));
            Assert.Equal(maximum ? new long[] { 2, 2 } : [1, 0], Run(region, Sample));
            var flat = Program(AtenOperations.Bind(schema, inputs, new(new AtenNone("dim"), new AtenFlag("keepdim", keep))));
            Assert.Equal(keep ? new long[] { 1, 1 } : [], flat.Values[^1].Dimensions.ToArray());
            Assert.Equal(new long[] { 2 }, Run(flat, special));
            Assert.Equal(new long[] { maximum ? 2 : 1 }, Run(flat, Sample));
        }

        foreach (long axis in new long[] { 0, -1 })
        {
            TensorSpec[] scalar = [new(ScalarType.Float32, [])];
            var op = AtenOperations.Bind(schema, scalar, new(new AtenInteger("dim", axis), new AtenFlag("keepdim", true)));
            var scalarRegion = new Region(scalar, [new(op, [0])], [1], 1024);
            Assert.Empty(scalarRegion.Values[^1].Dimensions);
            Assert.Equal(new long[] { 0 }, Run(scalarRegion, [float.NaN]));
        }
    }

    [Theory]
    [InlineData(7)]
    [InlineData(11)]
    [InlineData(13)]
    public void HardmaxRespectsOldFlatteningAndTheFirstMaximum(int opset)
    {
        var node = new NodeProto { OpType = "Hardmax", Input = { "t0" }, Output = { "t1" } };
        if (opset < 13) Assert.Null(OnnxOperations.Normalize(node, opset, 3));
        var op = Assert.IsType<AxisOperation>(OnnxOperations.Normalize(node, opset, 2));
        var result = Cpu.Execute(Program(op), [MemoryMarshal.AsBytes(Sample.AsSpan()).ToArray()], default, default);
        Assert.Equal(new float[] { 0, 0, 1, 0, 0, 0, 1, 0 }, MemoryMarshal.Cast<byte, float>(result.Tensors.Single()).ToArray());
    }

    [Fact]
    public void InvalidAxesVersionsAndBudgetsFailBeforeExecution()
    {
        var node = new NodeProto { OpType = "ArgMin", Input = { "t0" }, Output = { "t1" } };
        node.Attribute.Add(Int("select_last_index", 1));
        Assert.Null(OnnxOperations.Normalize(node, 11, 2));
        node.Attribute.Add(Int("axis", 2));
        Assert.Null(OnnxOperations.Normalize(node, 13, 2));
        node.Attribute[1].I = -3;
        Assert.Null(OnnxOperations.Normalize(node, 13, 2));
        node.Attribute[1].I = 0;
        node.Attribute.Add(Int("keepdims", 2));
        Assert.Null(OnnxOperations.Normalize(node, 13, 2));
        Assert.Throws<InvalidDataException>(() => Program(new IndexReduction(OperationKind.ArgMin, 2, true)));
        var op = new IndexReduction(OperationKind.ArgMax, 1, false, preferNaN: true);
        var region = Program(op);
        Assert.Throws<InvalidDataException>(() => new Region([region.Values[0]], region.Steps, [1], region.TensorBytes - 1));
        var copied = new Region([region.Values[0]], [region.Steps[0], new(new TensorOperation(OperationKind.Identity), [1])],
            [2], 1024);
        Assert.Equal(new long[] { 2, 2 }, Run(copied, Sample));
    }

    private static Region Program(PortableOperation op) =>
        new([new(ScalarType.Float32, [2, 4])], [new(op, [0])], [1], 2048);

    private static long[] Run(Region region, float[] values) =>
        MemoryMarshal.Cast<byte, long>(Cpu.Execute(region, [MemoryMarshal.AsBytes(values.AsSpan()).ToArray()],
            default, default).Tensors.Single()).ToArray();

    private static AttributeProto Int(string name, long value) => new() { Name = name, Type = Attr.Int, I = value };
}
