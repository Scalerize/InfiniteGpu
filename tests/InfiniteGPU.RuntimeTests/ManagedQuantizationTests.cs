using System.Numerics;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed class ManagedQuantizationTests
{
    private static byte[] Bytes<T>(params T[] data) where T : unmanaged =>
        MemoryMarshal.AsBytes(data.AsSpan()).ToArray();

    [Fact]
    public void DisabledCachePreservesInputAndProducesAllTrueMask()
    {
        var specs = new TensorSpec[] { new(ScalarType.Float32, [5]), new(ScalarType.Float32, [1]),
            new(ScalarType.Int32, [1]), new(ScalarType.Int32, [1]) };
        ReadOnlyMemory<byte>[] data = [Bytes(-3f, -1.5f, .5f, 1.5f, 3f), Bytes(1f), Bytes(0), Bytes(0)];
        var forward = new AffineSimulation(null, -2, 2, 0, false, false, true, 1, null, 0);
        var mask = new AffineSimulation(null, -2, 2, 1, false, false, true, 1, null, 0);
        byte[] Run(AffineSimulation op)
        {
            var output = RegionShapes.Infer(op, specs);
            var result = new byte[output.Bytes];
            ManagedLinearAlgebra.Run(op, specs, data, output, result, default);
            return result;
        }
        Assert.Equal(data[0].ToArray(), Run(forward));
        Assert.Equal(new byte[] { 1, 1, 1, 1, 1 }, Run(mask));
        data[3] = Bytes(1);
        Assert.Equal(Bytes(-2f, -2f, 0f, 2f, 2f), Run(forward));
        Assert.Equal(new byte[] { 0, 1, 1, 1, 0 }, Run(mask));
        data[3] = Bytes(2);
        Assert.Throws<InvalidDataException>(() => Run(mask));
        data[3] = Bytes(1);
        data[2] = Bytes(3);
        Assert.Throws<InvalidDataException>(() => Run(forward));
        data[2] = Bytes(0);
        foreach (float invalid in new[] { -1f, 0f, float.NaN, float.PositiveInfinity })
        {
            data[1] = Bytes(invalid);
            Assert.Throws<InvalidDataException>(() => Run(forward));
        }
    }

    [Fact]
    public void BackwardUsesTheSelectedChannelWithAnIndependentOuterAndInnerDimension()
    {
        var x = new TensorSpec(ScalarType.Float32, [2, 2, 2]);
        var scale = new TensorSpec(ScalarType.Float32, [2]);
        var spec = new[] { x, x, scale, scale };
        ReadOnlyMemory<byte>[] data = [Bytes(1f, 2f, 3f, 4f, 5f, 6f, 7f, 8f),
            Bytes(-5f, 2f, 10f, 2f, 5f, 0f, 1f, -8f), Bytes(1f, 2f), Bytes(0f, 0f)];
        byte[] Run(int index)
        {
            var op = new AffineSimulation(1, -2, 2, index, true, true, false, .5f, null, 0);
            var output = RegionShapes.Infer(op, spec);
            var result = new byte[output.Bytes];
            ManagedLinearAlgebra.Run(op, spec, data, output, result, default);
            return result;
        }
        Assert.Equal(Bytes(0f, 2f, 0f, 4f, 0f, 6f, 7f, 0f), Run(0));
        Assert.Equal(Bytes(4f, -6.75f), Run(1));
        Assert.Equal(Bytes(-3f, -11f), Run(2));
        spec[3] = new(ScalarType.Float32, [1]);
        Assert.Throws<InvalidDataException>(() => Run(2));
    }

    [Fact]
    public void MixedProductPreservesSignedWeightsAcrossVectorAndTailWithoutScratch()
    {
        int n = 2 * Vector<sbyte>.Count + 3;
        var source = Enumerable.Range(0, 2 * n).Select(i => (i % 7 - 2) * .5f).ToArray();
        var weights = Enumerable.Range(0, 3 * n).Select(i => unchecked((sbyte)(i * 13 + 128))).ToArray();
        var scales = new[] { .5f, 2f, .125f };
        var spec = new TensorSpec[] { new(ScalarType.Float32, [2, n]), new(ScalarType.Int8, [3, n]),
            new(ScalarType.Float32, [3]) };
        var op = new MatrixRoutine(MatrixFunction.WeightInt8);
        var layout = new MatrixLayout(op, spec);
        Assert.Equal(0L, layout.Workspace);
        Assert.Equal(6L * (2 * n + 1), layout.Work);
        var result = new byte[layout.Output.Bytes];
        ManagedLinearAlgebra.Run(op, spec, [Bytes(source), Bytes(weights), Bytes(scales)], layout.Output, result, default);
        var rows = MemoryMarshal.Cast<byte, float>(result);
        for (int i = 0; i < 2; ++i)
            for (int j = 0; j < 3; ++j)
            {
                float reference = 0;
                for (int k = 0; k < n; ++k)
                    reference += source[i * n + k] * weights[j * n + k];
                Assert.Equal(reference * scales[j], rows[3 * i + j]);
            }
        spec[1] = new(ScalarType.Int8, [n, 3]);
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(op, spec));
    }
}
