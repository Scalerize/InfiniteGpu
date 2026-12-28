using System.Runtime.InteropServices;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using AttributeKind = Onnx.AttributeProto.Types.AttributeType;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class TensorFactoryTests
{
    private static readonly RegionRuntime Cpu = new([OrtRegionBackend.Cpu(1)]);

    [Fact]
    public void EveryFactoryAndLabelPolicyHasANumericalProbe()
    {
        int count = 0;
        foreach (var kind in ProbeKind.All().Where(x => FactoryProbe.Supports(x.Operation)))
        {
            var probe = new CalibrationProbe(kind, 13);
            Assert.Equal(kind, ProbeKind.Of(probe.Program, probe.Program.Steps[0]));
            var (data, expected) = probe.Data(4);
            var actual = Assert.Single(Cpu.Execute(probe.Program, data, default, default).Tensors);
            if (SignalWindow.Supports(kind.Operation)) SpatialNormTests.Compare(kind.Operation.ToString(), expected, actual);
            else Assert.Equal(expected, actual);
            count++;
        }
        Assert.Equal(29, count);
    }

    [Theory]
    [InlineData(9)]
    [InlineData(20)]
    [InlineData(21)]
    [InlineData(23)]
    [InlineData(24)]
    [InlineData(25)]
    public void ImmutableShapeAndTypedValueAgreeWithOnnxAndAten(int revision)
    {
        var shape = new TensorProto { Name = "t0", Dims = { 2 }, DataType = 7, Int64Data = { 3, 5 } };
        var node = new NodeProto { OpType = "ConstantOfShape", Input = { "t0" }, Output = { "t1" } };
        Assert.Null(OnnxOperations.Normalize(node, revision, 1));
        var zero = Assert.IsType<DenseFill>(OnnxOperations.Normalize(node, revision, 1, shape));
        Assert.Equal(0f, zero.Floating);
        node.Attribute.Add(new AttributeProto { Name = "value", Type = AttributeKind.Tensor,
            T = new TensorProto { Dims = { 1 }, DataType = 1, RawData = ByteString.CopyFrom(BitConverter.GetBytes(-1.25f)) } });
        var op = Assert.IsType<DenseFill>(OnnxOperations.Normalize(node, revision, 1, shape));
        var aten = AtenOperations.BindCall(AtenOperations.Resolve("new_full", "")!,
            [new(ScalarType.Float32, [2])], new(new AtenIntegers("size", [3, 5]), new AtenNumber("fill_value", -1.25)));
        var py = Assert.IsType<DenseFill>(aten.Operation);
        Assert.Equal(op.Dimensions.ToArray(), py.Dimensions.ToArray());
        Assert.Equal(op.Floating, py.Floating);
        var region = new Region([new(ScalarType.Int64, [2])], [new(op, [0])], [1], 2048);
        var source = ModelProto.Parser.ParseFrom(RegionModel.Compile(region, default));
        source.OpsetImport[0].Version = revision;
        source.Graph.Node.Clear();
        source.Graph.Node.Add(node);
        byte[][] data = [Longs(3, 5)];
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        var expected = OnnxRevisionTests.RunOriginal(source, region, data, options);
        Assert.Equal(expected, Assert.Single(Cpu.Execute(region, data, default, default).Tensors));
        shape.Int64Data[0] = 0;
        Assert.Null(OnnxOperations.Normalize(node, revision, 1, shape));
        shape.Int64Data[0] = 10;
        node.Attribute[0].T.FloatData.Add(1);
        Assert.Null(OnnxOperations.Normalize(node, revision, 1, shape));
    }

    [Theory]
    [InlineData(9)]
    [InlineData(22)]
    public void RectangularDiagonalUsesSignedOffsetsAndRequestedType(int revision)
    {
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        foreach (long offset in new long[] { -5, -1, 0, 3, 6 })
        {
            var node = new NodeProto { OpType = "EyeLike", Input = { "t0" }, Output = { "t1" },
                Attribute = { Axis("k", offset), Axis("dtype", 7) } };
            var op = Assert.IsType<IdentityMatrix>(OnnxOperations.Normalize(node, revision, 2));
            var region = new Region([new(ScalarType.Float32, [4, 5])], [new(op, [0])], [1], 1024);
            var source = ModelProto.Parser.ParseFrom(RegionModel.Compile(region, default));
            source.OpsetImport[0].Version = revision;
            source.Graph.Node[0] = node;
            byte[][] input = [new byte[80]];
            byte[] expected = Longs([.. Enumerable.Range(0, 20).Select(i => i % 5 - i / 5 == offset ? 1L : 0L)]);
            Assert.Equal(expected, OnnxRevisionTests.RunOriginal(source, region, input, options));
            Assert.Equal(expected, Assert.Single(Cpu.Execute(region, input, default, default).Tensors));
        }
    }

    [Theory]
    [InlineData(9)]
    [InlineData(11)]
    public void ClassAxisAndNegativeLabelsMatchTheirSourceRevision(int revision)
    {
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        foreach (int axis in new[] { -3, -1, 0, 1, 2 })
        {
            var node = new NodeProto { OpType = "OneHot", Input = { "t0", "depth", "t1" }, Output = { "t2" },
                Attribute = { Axis("axis", axis) } };
            var depth = new TensorProto { Name = "depth", DataType = 7, Int64Data = { 3 } };
            Assert.Null(OnnxOperations.Normalize(node, revision, 2));
            var op = Assert.IsType<CategoryIndicator>(OnnxOperations.Normalize(node, revision, 2, depth));
            var region = new Region([new(ScalarType.Int64, [2, 4]), new(ScalarType.Float32, [2])],
                [new(op, [0, 1])], [2], 2048);
            var source = ModelProto.Parser.ParseFrom(RegionModel.Compile(region, default));
            source.OpsetImport[0].Version = revision;
            source.Graph.Node.Clear();
            source.Graph.Node.Add(node);
            source.Graph.Initializer.Add(depth);
            byte[][] input = [Longs(-5, -3, -1, 0, 1, 2, 3, 4), BitConverter.GetBytes(-2f).Concat(BitConverter.GetBytes(7f)).ToArray()];
            var expected = new float[24];
            Array.Fill(expected, -2f);
            int position = axis < 0 ? axis + 3 : axis;
            int width = position switch { 0 => 8, 1 => 4, _ => 1 };
            var labels = MemoryMarshal.Cast<byte, long>(input[0]);
            for (int i = 0; i < labels.Length; ++i)
            {
                long code = labels[i];
                if (revision >= 11 && code < 0) code += 3;
                if ((ulong)code < 3)
                    expected[(i / width * 3 + code) * width + i % width] = 7;
            }
            byte[] reference = MemoryMarshal.AsBytes(expected.AsSpan()).ToArray();
            if (revision == 11) Assert.Equal(reference, OnnxRevisionTests.RunOriginal(source, region, input, options));
            Assert.Equal(reference, Assert.Single(Cpu.Execute(region, input, default, default).Tensors));
            depth.Int64Data[0] = -1;
            Assert.Null(OnnxOperations.Normalize(node, revision, 2, depth));
        }
    }

    [Fact]
    public void RejectsUncheckedClassIndicesUnboundedShapesAndDynamicDimensions()
    {
        var labels = new TensorSpec(ScalarType.Int64, [2]);
        var indicator = new CategoryIndicator(3);
        var region = new Region([labels], [new(indicator, [0])], [1], 512);
        region.ValidateIndexedInputs([Longs(0, 2)], default);
        Assert.Throws<InvalidDataException>(() => region.ValidateIndexedInputs([Longs(-1, 2)], default));
        Assert.Throws<InvalidDataException>(() => region.ValidateIndexedInputs([Longs(3, 2)], default));
        Assert.Throws<NotSupportedException>(() => new Region([labels], [new(new AxisRange(0), [0]),
            new(indicator, [1])], [2], 2048));
        Assert.Throws<NotSupportedException>(() => AtenOperations.BindCall(AtenOperations.Resolve("one_hot", "")!,
            [labels], new()));
        Assert.Throws<InvalidDataException>(() => new Region([labels], [new(new DenseFill([2048, 1024], 0f), [0])], [1], 2048));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new AxisRange(1), [labels]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new CategoryIndicator(2, 2), [labels]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new IdentityMatrix(), [labels]));
    }

    private static AttributeProto Axis(string name, long value) => new() { Name = name, Type = AttributeKind.Int, I = value };
    private static byte[] Longs(params long[] data) => MemoryMarshal.AsBytes(data.AsSpan()).ToArray();
}
