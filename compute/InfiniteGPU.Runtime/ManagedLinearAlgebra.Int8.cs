using System.Numerics;
using System.Runtime.InteropServices;

namespace InfiniteGPU.Runtime;

internal static partial class ManagedLinearAlgebra
{
    // A [M,K] x signed B [N,K]. Widen in registers without materializing a float weight matrix.
    private static void ScaledProduct(MatrixLayout shape, ReadOnlyMemory<byte>[] data, Span<byte> result,
        CancellationToken token)
    {
        var a = MemoryMarshal.Cast<byte, float>(data[0].Span);
        var b = MemoryMarshal.Cast<byte, sbyte>(data[1].Span);
        var scales = MemoryMarshal.Cast<byte, float>(data[2].Span);
        var target = MemoryMarshal.Cast<byte, float>(result);
        int width = shape.Columns, lanes = Vector<float>.Count;
        for (int i = 0; i < shape.Rows; ++i)
        {
            var row = a.Slice(i * width, width);
            for (int j = 0; j < shape.Width; ++j)
            {
                token.ThrowIfCancellationRequested();
                var weights = b.Slice(j * width, width);
                var acc0 = Vector<float>.Zero;
                var acc1 = Vector<float>.Zero;
                var acc2 = Vector<float>.Zero;
                var acc3 = Vector<float>.Zero;
                int k = 0;
                if (Vector.IsHardwareAccelerated)
                    for (; k <= width - Vector<sbyte>.Count; k += Vector<sbyte>.Count)
                    {
                        if ((k & 4095) == 0) token.ThrowIfCancellationRequested();
                        Vector.Widen(new Vector<sbyte>(weights[k..]), out var low, out var high);
                        Vector.Widen(low, out var w0, out var w1);
                        Vector.Widen(high, out var w2, out var w3);
                        acc0 += new Vector<float>(row[k..]) * Vector.ConvertToSingle(w0);
                        acc1 += new Vector<float>(row[(k + lanes)..]) * Vector.ConvertToSingle(w1);
                        acc2 += new Vector<float>(row[(k + 2 * lanes)..]) * Vector.ConvertToSingle(w2);
                        acc3 += new Vector<float>(row[(k + 3 * lanes)..]) * Vector.ConvertToSingle(w3);
                    }
                float dot = Vector.Sum((acc0 + acc1) + (acc2 + acc3));
                for (; k < width; ++k)
                {
                    if ((k & 4095) == 0) token.ThrowIfCancellationRequested();
                    dot += row[k] * weights[k];
                }
                target[i * shape.Width + j] = scales[j] * dot;
            }
        }
    }
}
