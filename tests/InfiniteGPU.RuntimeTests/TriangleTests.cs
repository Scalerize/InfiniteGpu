using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Onnx;
using Xunit;
using AttributeKind = Onnx.AttributeProto.Types.AttributeType;

namespace InfiniteGPU.RuntimeTests;

public sealed class TriangleTests
{
    [Theory]
    [InlineData(ScalarType.Float32)]
    [InlineData(ScalarType.Int64)]
    [InlineData(ScalarType.Bool)]
    public void OnnxAndAtenPreserveEveryRetainedElement(ScalarType type)
    {
        long[] shape = [2, 3, 5];
        var spec = new TensorSpec(type, shape);
        const int length = 30;
        int width = spec.Bytes / length;
        byte[] source = type switch
        {
            ScalarType.Float32 => MemoryMarshal.AsBytes(Enumerable.Range(0, length)
                .Select(i => i == 7 ? -0f : i == 25 ? float.NaN : i - 11.5f).ToArray().AsSpan()).ToArray(),
            ScalarType.Int64 => MemoryMarshal.AsBytes(Enumerable.Range(0, length)
                .Select(i => i == 17 ? long.MinValue : long.MaxValue - i).ToArray().AsSpan()).ToArray(),
            _ => [.. Enumerable.Range(0, length).Select(i => (byte)(i % 2))]
        };
        var runtime = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        foreach (bool upper in new[] { true, false })
        foreach (long diagonal in new[] { long.MinValue, -3, -1, 0, 1, 4, 5, long.MaxValue })
        {
            var node = Source(upper);
            node.Input.Add("k");
            var k = new TensorProto { Name = "k", DataType = (int)ScalarType.Int64, Int64Data = { diagonal } };
            var operation = Assert.IsType<Triangle>(OnnxOperations.Normalize(node, 14, 3, k));
            var schema = AtenOperations.Resolve(upper ? "triu" : "tril", "")!;
            var call = AtenOperations.BindCall(schema, [spec], new(new AtenInteger("diagonal", diagonal)));
            Assert.Equal(operation, Assert.IsType<Triangle>(call.Operation));
            byte[] expected = new byte[source.Length];
            for (int i = 0; i < length; i++)
            {
                int offset = i % 5 - i / 5 % 3;
                if (upper ? offset >= diagonal : offset <= diagonal)
                    source.AsSpan(i * width, width).CopyTo(expected.AsSpan(i * width));
            }
            int budget = 2 * spec.Bytes + sizeof(long);
            Runtime.TensorRegion Build(int bytes) => new([spec], [new(operation, [0])], [1], bytes);
            Assert.Throws<InvalidDataException>(() => Build(budget - 1));
            var graph = Build(budget);
            Assert.Equal(budget, graph.TensorBytes);
            var result = Assert.Single(runtime.Execute(graph, [source], default, default).Tensors);
            Assert.Equal(expected, result);
        }
    }

    [Fact]
    public void OnlyAnOptionalStaticInt64ScalarCanSelectADiagonal()
    {
        var node = Source(true);
        node.Attribute.Clear();
        Assert.Null(OnnxOperations.Normalize(node, 13, 2));
        Assert.Null(OnnxOperations.Normalize(node, 14, 1));
        Assert.Equal(new Triangle(true), OnnxOperations.Normalize(node, 14, 2));
        node.Input.Add("");
        Assert.Equal(new Triangle(true), OnnxOperations.Normalize(node, 14, 2));
        node.Input[1] = "k";
        Assert.Null(OnnxOperations.Normalize(node, 14, 2));
        var k = new TensorProto { Name = "other", DataType = (int)ScalarType.Int64, Int64Data = { 1 } };
        Assert.Null(OnnxOperations.Normalize(node, 14, 2, k));
        k.Name = "k";
        Assert.Equal(new Triangle(true, 1), OnnxOperations.Normalize(node, 14, 2, k));
        k.Dims.Add(1);
        Assert.Null(OnnxOperations.Normalize(node, 14, 2, k));
        k.Dims.Clear();
        k.Int64Data.Clear();
        k.Int32Data.Add(1);
        k.DataType = (int)ScalarType.Int32;
        Assert.Null(OnnxOperations.Normalize(node, 14, 2, k));
        node.Input.RemoveAt(1);
        node.Attribute.Add(new AttributeProto { Name = "upper", Type = AttributeKind.Int, I = 2 });
        Assert.Null(OnnxOperations.Normalize(node, 14, 2));
        node.Attribute[0].I = 0;
        Assert.Equal(new Triangle(false), OnnxOperations.Normalize(node, 14, 2));
        node.Attribute.Add(node.Attribute[0].Clone());
        Assert.Null(OnnxOperations.Normalize(node, 14, 2));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new Triangle(true), [new(ScalarType.Float32, [8])]));
    }

    private static NodeProto Source(bool upper) => new()
    {
        OpType = "Trilu", Input = { "x" }, Output = { "y" },
        Attribute = { new AttributeProto { Name = "upper", Type = AttributeKind.Int, I = upper ? 1 : 0 } }
    };
}
