using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed class XorReductionTests
{
    [Theory]
    [InlineData(ScalarType.Float32)]
    [InlineData(ScalarType.Int32)]
    [InlineData(ScalarType.Float64)]
    [InlineData(ScalarType.Int64)]
    [InlineData(ScalarType.Bool)]
    public void MixedAxesRetainTheExactWords(ScalarType type)
    {
        const int rows = 3, height = 5, width = 1103;
        var spec = new TensorSpec(type, [rows, height, width]);
        var input = new byte[spec.Bytes];
        var words = new ulong[rows * height * width];
        for (int i = 0; i < words.Length; ++i)
        {
            long value = (i % 113 - 61L) * 65537;
            switch (type)
            {
                case ScalarType.Float32:
                    float x = i % 19 == 0 ? -0.0f : value / 7f;
                    MemoryMarshal.Cast<byte, float>(input.AsSpan())[i] = x;
                    words[i] = BitConverter.DoubleToUInt64Bits(x);
                    break;
                case ScalarType.Int32:
                    MemoryMarshal.Cast<byte, int>(input.AsSpan())[i] = (int)value;
                    words[i] = unchecked((ulong)value);
                    break;
                case ScalarType.Bool:
                    words[i] = input[i] = (byte)(i & 1);
                    break;
                default:
                    words[i] = MemoryMarshal.Cast<byte, ulong>(input.AsSpan())[i] = unchecked((ulong)(value << 28));
                    break;
            }
        }
        foreach (uint axes in new uint[] { 1, 2, 3, 4, 5, 6, 7 })
        {
            long[] dimensions = [.. Enumerable.Range(0, 3).Where(i => (axes & 1u << i) != 0).Select(i => (long)i)];
            var op = new TensorSeries(OperationKind.ReduceXor, dimensions: dimensions, variant: true);
            var program = new Runtime.TensorRegion([spec], [new(op, [0])], [1], 1 << 20);
            var output = program.Values[^1];
            Assert.Equal(ScalarType.UInt64, output.Type);
            var expected = new ulong[output.Bytes / sizeof(ulong)];
            for (int i = 0; i < words.Length; ++i)
            {
                int offset = (axes & 1) == 0 ? i / (height * width) : 0;
                if ((axes & 2) == 0) offset = offset * height + i / width % height;
                if ((axes & 4) == 0) offset = offset * width + i % width;
                expected[offset] ^= words[i];
            }
            var result = RegionRuntime.ManagedOnly.Execute(program, [input], default, default);
            Assert.True(Assert.Single(result.Tensors).AsSpan().SequenceEqual(MemoryMarshal.AsBytes(expected.AsSpan())));
        }
    }
}
