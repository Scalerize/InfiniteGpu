using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class ActivatedProductProbe
{
    internal static TensorRegion Build(ProbeKind kind, int side)
    {
        var op = new ActivatedProduct(kind.UseGelu, .5f, -2f);
        TensorSpec[] inputs = [new(ScalarType.Float32, [side, 2]), new(ScalarType.Float32, [2, side]),
            new(ScalarType.Float32, [side])];
        return new(inputs, [new(op, [0, 1, 2])], [3], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int side, int seed)
    {
        var op = (ActivatedProduct)program.Steps[0].Operation;
        // Keep |x| <= 9/16 after the weighted sum so the independent erf series
        // stays in its proven interval even for a negative seed.
        float[] Series(int n, int stride) =>
            [.. Enumerable.Range(0, n).Select(i => ((int)((uint)(seed + i * stride) % 17) - 8) / 32f)];
        var a = Series(2 * side, 7);
        var b = Series(2 * side, 3);
        var c = Series(side, 5);
        var result = new float[side * side];
        for (int i = 0; i < side; ++i)
        for (int j = 0; j < side; ++j)
        {
            float dot = a[i * 2] * b[j] + a[i * 2 + 1] * b[side + j];
            float x = dot * op.Product.Alpha + c[j] * op.Product.Beta;
            result[i * side + j] = op.UseGelu
                ? .5f * x * (1 + CalibrationProbe.Erf(x / MathF.Sqrt(2))) : Math.Max(0, x);
        }
        return ([Bytes(a), Bytes(b), Bytes(c)], Bytes(result));

        static byte[] Bytes(float[] items) => MemoryMarshal.AsBytes(items.AsSpan()).ToArray();
    }
}
