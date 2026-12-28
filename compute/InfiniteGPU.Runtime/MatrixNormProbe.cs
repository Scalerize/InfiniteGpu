using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class MatrixNormProbe
{
    internal static TensorRegion Build(ProbeKind kind, int side)
    {
        PortableOperation op = kind.Operation switch
        {
            OperationKind.ColumnNorm => new ColumnNorm(0, 1, kind.Minimum, false),
            OperationKind.SliceRenorm => new SliceRenorm(0, .875f),
            OperationKind.Vandermonde => new PowerBasis(4, !kind.Invert),
            _ => throw new InvalidDataException("Unknown matrix probe.")
        };
        return new([new(ScalarType.Float32, [side, 3])], [new(op, [0])], [1], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int side, int seed)
    {
        float[] x = [.. Enumerable.Range(0, side * 3).Select(i => ((seed + i * 5) % 21 - 10) * .125f)];
        float[] result = new float[program.Values[^1].Bytes / sizeof(float)];
        switch (program.Steps[0].Operation)
        {
            case ColumnNorm matrix:
            {
                float[] sums = new float[3];
                for (int i = 0; i < x.Length; ++i) sums[i % 3] += Math.Abs(x[i]);
                result[0] = matrix.Minimum ? sums.Min() : sums.Max();
                break;
            }
            case SliceRenorm norm:
                for (int i = 0; i < x.Length; i += 3)
                {
                    float sum = x[i] * x[i] + x[i + 1] * x[i + 1] + x[i + 2] * x[i + 2];
                    float length = MathF.Sqrt(sum);
                    float ratio = length > norm.Maximum ? norm.Maximum / (length + 1e-7f) : 1f;
                    for (int j = i; j < i + 3; j++) result[j] = ratio * x[j];
                }
                break;
            case PowerBasis basis:
                for (int i = 0; i < x.Length; ++i)
                for (int j = 0; j < basis.Columns; ++j)
                    result[i * basis.Columns + j] = MathF.Pow(x[i], basis.Ascending ? j : basis.Columns - 1 - j);
                break;
            default: throw new InvalidDataException("Unknown matrix probe.");
        }
        return ([MemoryMarshal.AsBytes(x.AsSpan()).ToArray()], MemoryMarshal.AsBytes(result.AsSpan()).ToArray());
    }
}
