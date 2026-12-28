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

public sealed class CumulativeProductTests
{
    private static readonly RegionRuntime Cpu = new([OrtRegionBackend.Cpu(1)]);

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void ScanPreservesTheOrderAndTheMultiplicativeIdentity(bool reverse, bool exclusive)
    {
        long[] source = [-3, 5, 6, 8, 41, -33, 7, 8, 1, 0, 5, 12];
        int[] dimensions = [2, 3, 2];
        foreach (int axis in new[] { 0, -2, 2 })
        {
            var parameter = new TensorProto
            {
                Name = "axis", DataType = 6, RawData = ByteString.CopyFrom(BitConverter.GetBytes(axis))
            };
            var node = new NodeProto
            {
                OpType = "CumProd", Input = { "input", "axis" }, Output = { "output" },
                Attribute =
                {
                    new AttributeProto { Name = "exclusive", Type = Attr.Int, I = exclusive ? 1 : 0 },
                    new AttributeProto { Name = "reverse", Type = Attr.Int, I = reverse ? 1 : 0 }
                }
            };
            var scan = Assert.IsType<CumulativeProduct>(OnnxOperations.Normalize(node, 26, 3, parameter));
            Assert.Null(OnnxOperations.Normalize(node, 25, 3, parameter));
            Assert.Null(OnnxOperations.Normalize(node, 26, 3));
            parameter.Dims.Add(1);
            Assert.Null(OnnxOperations.Normalize(node, 26, 3, parameter));
            var region = new Region([new(ScalarType.Int64, [2, 3, 2])], [new(scan, [0])], [1], 2048);
            var result = Cpu.Execute(region, [MemoryMarshal.AsBytes(source.AsSpan()).ToArray()], default, default).Tensors[0];
            var values = MemoryMarshal.Cast<byte, long>(result);
            int dim = (axis + dimensions.Length) % dimensions.Length;
            int stride = dimensions.Skip(dim + 1).Aggregate(1, (a, b) => a * b);
            for (int i = 0; i < source.Length; i++)
            {
                int position = i / stride % dimensions[dim];
                long expected = 1;
                for (int j = 0; j < dimensions[dim]; j++)
                    if (j == position ? !exclusive : reverse ? j > position : j < position)
                        expected *= source[i + (j - position) * stride];
                Assert.Equal(expected, values[i]);
            }
        }
    }

    [Fact]
    public void ProductsRoundOnlyAtVisibleOutputsAndNeverExceedTheWorkspace()
    {
        var spec = new TensorSpec(ScalarType.Float32, [2, 4]);
        var signature = AtenOperations.Resolve("cumprod", "")!;
        var op = AtenOperations.Bind(signature, [spec], new(new AtenInteger("dim", -1)));
        var product = Assert.IsType<CumulativeProduct>(op);
        Assert.True(product.Wide);
        long limit = 2L * spec.Bytes + product.Workspace(spec.Dimensions.AsSpan(), spec.Bytes);
        var region = new Region([spec], [new(product, [0])], [1], limit);
        Assert.Equal(limit, region.TensorBytes);
        Assert.Throws<InvalidDataException>(() => new Region([spec], [new(product, [0])], [1], limit - 1));
        Assert.Throws<NotSupportedException>(() => product.Length([CumulativeProduct.MaximumLength + 1]));
        float[] data = [1.1f, 1.7f, -.3f, 4, .000001f, 1.003f, 1.1f, -.3f];
        var result = Cpu.Execute(region, [MemoryMarshal.AsBytes(data.AsSpan()).ToArray()], default, default);
        var actual = MemoryMarshal.Cast<byte, float>(result.Tensors.Single());
        for (int row = 0; row < 2; row++)
        {
            double total = 1;
            for (int j = row * 4; j < (row + 1) * 4; j++)
            {
                total *= data[j];
                Assert.Equal((float)total, actual[j]);
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AOneElementAxisDoesNotRequireASplit(bool exclusive)
    {
        var op = new CumulativeProduct(1, exclusive, true);
        var program = new Region([new(ScalarType.Float32, [2, 1])], [new(op, [0])], [1], 256);
        float[] values = [-.25f, 0];
        var result = Cpu.Execute(program, [MemoryMarshal.AsBytes(values.AsSpan()).ToArray()], default, default);
        Assert.Equal(exclusive ? new[] { 1f, 1f } : values,
            MemoryMarshal.Cast<byte, float>(result.Tensors.Single()).ToArray());
    }
}
