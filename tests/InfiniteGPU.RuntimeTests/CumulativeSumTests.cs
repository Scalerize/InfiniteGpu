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
using Attr = Onnx.AttributeProto.Types.AttributeType;

namespace InfiniteGPU.RuntimeTests;

public sealed class CumulativeSumTests
{
    private static readonly RegionRuntime Cpu = new([OrtRegionBackend.Cpu(1)]);

    [Theory]
    [InlineData(11, false)]
    [InlineData(13, true)]
    [InlineData(14, false)]
    [InlineData(25, true)]
    public void ScanMatchesIndependentPrefixesAndSuffixes(int opset, bool raw)
    {
        long[] source = [-3, 5, 6, 8, 41, -33, 7, 8, 1, 0, 5, 12];
        int[] dimensions = [2, 3, 2];
        foreach (bool exclusive in new[] { true, false })
        foreach (bool reverse in new[] { true, false })
        foreach (int axis in new[] { 0, -2, 2 })
        {
            var parameter = new TensorProto { Name = "axis", DataType = raw ? 6 : 7 };
            if (raw) parameter.RawData = ByteString.CopyFrom(BitConverter.GetBytes(axis));
            else parameter.Int64Data.Add(axis);
            var node = new NodeProto
            {
                OpType = "CumSum", Input = { "input", "axis" }, Output = { "output" },
                Attribute =
                {
                    new AttributeProto { Name = "exclusive", Type = Attr.Int, I = exclusive ? 1 : 0 },
                    new AttributeProto { Name = "reverse", Type = Attr.Int, I = reverse ? 1 : 0 }
                }
            };
            var scan = Assert.IsType<CumulativeSum>(OnnxOperations.Normalize(node, opset, 3, parameter));
            var region = new Region([new(ScalarType.Int64, [2, 3, 2])], [new(scan, [0])], [1], 2048);
            var result = Cpu.Execute(region, [MemoryMarshal.AsBytes(source.AsSpan()).ToArray()], default, default).Tensors[0];
            var values = MemoryMarshal.Cast<byte, long>(result);
            int dim = (axis + dimensions.Length) % dimensions.Length;
            int stride = dimensions.Skip(dim + 1).Aggregate(1, (a, b) => a * b);
            for (int i = 0; i < source.Length; i++)
            {
                int position = i / stride % dimensions[dim];
                long expected = 0;
                for (int j = 0; j < dimensions[dim]; j++)
                    if (j == position ? !exclusive : reverse ? j > position : j < position)
                        expected += source[i + (j - position) * stride];
                Assert.Equal(expected, values[i]);
            }
        }
    }

    [Fact]
    public void Float32CaptureKeepsTheAtenCpuAccumulatorPrecision()
    {
        var spec = new TensorSpec(ScalarType.Float32, [4]);
        var signature = AtenOperations.Resolve("cumsum", "")!;
        var op = AtenOperations.Bind(signature, [spec], new(new AtenInteger("dim", -1)));
        var region = new Region([spec], [new(op, [0])], [1], 104);
        var normal = new Region([spec], [new(new CumulativeSum(-1), [0])], [1], 40);
        Assert.True(Assert.IsType<CumulativeSum>(op).Wide);
        Assert.Equal(104, region.TensorBytes);
        Assert.NotEqual(ProbeKind.Of(region, region.Steps[0]), ProbeKind.Of(normal, normal.Steps[0]));
        Assert.Throws<InvalidDataException>(() => new Region([spec], [new(op, [0])], [1], 103));
        float[] data = [16_777_216f, 1, -16_777_216f, 2];
        float[] Run(Region program) => MemoryMarshal.Cast<byte, float>(Cpu.Execute(program,
            [MemoryMarshal.AsBytes(data.AsSpan()).ToArray()], default, default).Tensors[0]).ToArray();
        Assert.Equal(new float[] { 16_777_216f, 16_777_216f, 1, 3 }, Run(region));
        Assert.Equal(new float[] { 16_777_216f, 16_777_216f, 0, 2 }, Run(normal));
    }

    [Fact]
    public void InvalidAxisOrFlagsCannotBeTreatedAsDefaults()
    {
        var node = new NodeProto { OpType = "CumSum", Input = { "x", "k" }, Output = { "y" } };
        var axis = new TensorProto { Name = "k", DataType = 7, Int64Data = { 0 } };
        Assert.Null(OnnxOperations.Normalize(node, 10, 2, axis));
        Assert.Null(OnnxOperations.Normalize(node, 14, 2));
        axis.Dims.Add(1);
        Assert.Null(OnnxOperations.Normalize(node, 14, 2, axis));
        axis.Dims.Clear();
        axis.Int64Data[0] = -3;
        Assert.Null(OnnxOperations.Normalize(node, 14, 2, axis));
        axis.Int64Data[0] = -2;
        node.Attribute.Add(new AttributeProto { Name = "reverse", Type = Attr.Int, I = 2 });
        Assert.Null(OnnxOperations.Normalize(node, 14, 2, axis));
        node.Attribute[0].I = 1;
        Assert.NotNull(OnnxOperations.Normalize(node, 14, 2, axis));
        axis.RawData = ByteString.CopyFrom(new byte[8]);
        Assert.Null(OnnxOperations.Normalize(node, 14, 2, axis));
    }
}
