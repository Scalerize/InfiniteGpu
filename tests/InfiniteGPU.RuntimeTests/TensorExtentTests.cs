using System.Runtime.InteropServices;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class TensorExtentTests
{
    private static readonly RegionRuntime Cpu = new([OrtRegionBackend.Cpu(1)]);

    [Fact]
    public void EveryDeclaredRevisionMatchesItsSourceGraph()
    {
        int compared = 0;
        foreach (var schema in LibrarySchemas.Standard.EnumerateSignatures()
                     .Where(s => s.Domain == "" && s.Name is "Shape" or "Size"))
        {
            int opset = Math.Max(OnnxOperations.MinimumOpset, schema.Since!.Value);
            bool sliced = schema.Name == "Shape" && opset >= 15;
            var node = new NodeProto { OpType = schema.Name, Input = { "t0" }, Output = { "t1" } };
            if (sliced)
            {
                node.Attribute.Add(Axis("start", -3));
                node.Attribute.Add(Axis("end", -1));
            }
            var extent = Assert.IsType<TensorExtent>(OnnxOperations.Normalize(node, opset, 4));
            var program = Build(extent, ScalarType.Float32, [2, 3, 5, 7]);
            long[] expected = schema.Name == "Size" ? [210] : sliced ? [3, 5] : [2, 3, 5, 7];
            var source = ModelProto.Parser.ParseFrom(RegionModel.Compile(program, default));
            source.OpsetImport[0].Version = opset;
            source.Graph.Node[0] = node;
            using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
            using var session = new InferenceSession(source.ToByteArray(), options);
            using var native = session.Run(new[]
            {
                NamedOnnxValue.CreateFromTensor("t0", new DenseTensor<float>(new float[210], [2, 3, 5, 7]))
            });
            Assert.Equal(expected, native.Single().AsTensor<long>().ToArray());
            Assert.Equal(expected, Run(program));
            var shape = program.Values[^1].Dimensions;
            if (schema.Name == "Size") Assert.Empty(shape);
            else Assert.Equal(expected.LongLength, Assert.Single(shape));
            compared++;
        }
        Assert.Equal(15, compared);
    }

    [Theory]
    [InlineData(ScalarType.Float32)]
    [InlineData(ScalarType.Bool)]
    [InlineData(ScalarType.Int64)]
    public void NegativeClampedAndScalarExtentsUseInt64(ScalarType type)
    {
        var all = new TensorExtent(OperationKind.Shape, long.MinValue, long.MaxValue);
        Assert.Equal([2L, 3, 4], Run(Build(all, type, [2, 3, 4])));
        var tail = new TensorExtent(OperationKind.Shape, -2);
        Assert.Equal([3L, 4], Run(Build(tail, type, [2, 3, 4])));
        Assert.Equal([1L], Run(Build(new(OperationKind.Size), type, [])));
    }

    [Fact]
    public void ShapeOutputCanFeedAnInt64ConsumerWithoutCastingOrReturningRawIndices()
    {
        var region = new Region([new(ScalarType.Float32, [3, 4])],
            [new(new TensorExtent(OperationKind.Shape), [0]), new(new TensorExtent(OperationKind.Size), [1])],
            [1, 2], 72);
        var result = Cpu.Execute(region, [new byte[48]], default, default);
        Assert.Equal([3L, 4], MemoryMarshal.Cast<byte, long>(result.Tensors[0]).ToArray());
        Assert.Equal([2L], MemoryMarshal.Cast<byte, long>(result.Tensors[1]).ToArray());
        Assert.Equal(3, RegionWork.Estimate(region));
        Assert.Throws<InvalidDataException>(() => new Region([new(ScalarType.Int64, [2])],
            [new(new TensorExtent(OperationKind.Size), [0])], [0], 24));
    }

    [Fact]
    public void UnsupportedEmptyOutputsAndInvalidSchemasStayOutsidePortableExecution()
    {
        var node = new NodeProto { OpType = "Shape", Input = { "x" }, Output = { "y" } };
        Assert.Null(OnnxOperations.Normalize(node, 18, 0));
        node.Attribute.Add(Axis("start", 1));
        Assert.Null(OnnxOperations.Normalize(node, 13, 2));
        node.Attribute.Add(Axis("end", 0));
        Assert.Null(OnnxOperations.Normalize(node, 18, 2));
        node.Attribute[1] = Axis("start", 0);
        Assert.Null(OnnxOperations.Normalize(node, 18, 2));
        node.OpType = "Size";
        Assert.Null(OnnxOperations.Normalize(node, 18, 2));
        Assert.Throws<ArgumentException>(() => new TensorExtent(OperationKind.Size, 1));
        Assert.Throws<ArgumentException>(() => new TensorExtent(OperationKind.Gather));
        Assert.Throws<InvalidDataException>(() => Build(new(OperationKind.Shape, 4, 2), ScalarType.Float32, [1, 2]));
        Assert.Throws<InvalidDataException>(() => new Region([new(ScalarType.Bool, [3, 4])],
            [new(new TensorExtent(OperationKind.Shape), [0])], [1], 27));
    }

    private static Region Build(TensorExtent extent, ScalarType type, long[] dimensions) =>
        new([new(type, dimensions)], [new(extent, [0])], [1], 4096);

    private static long[] Run(Region region)
    {
        var result = Cpu.Execute(region, [new byte[region.Values[0].Bytes]], default, default);
        Assert.Equal(Processor.Cpu, result.ObservedTarget.Processor);
        return MemoryMarshal.Cast<byte, long>(Assert.Single(result.Tensors)).ToArray();
    }

    private static AttributeProto Axis(string name, long value) =>
        new() { Name = name, I = value, Type = AttributeProto.Types.AttributeType.Int };
}
