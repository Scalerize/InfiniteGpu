using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using static InfiniteGPU.Compute.Operators.OperationKind;

namespace InfiniteGPU.Runtime;

internal static class ContractionProbe
{
    internal static TensorRegion Build(ProbeKind kind, int side)
    {
        static TensorSpec F(params long[] shape) => new(ScalarType.Float32, shape);
        TensorSpec[] inputs = kind.Operation switch
        {
            CrossProduct => kind.LeadingAxis ? [F(3, side), F(3, side)] : [F(side, 3), F(side, 3)],
            KroneckerProduct => [F(2, side), F(2, 2)],
            BilinearProduct => kind.BilinearBias
                ? [F(side, 2), F(side, 3), F(2, 2, 3), F(2)] : [F(side, 2), F(side, 3), F(2, 2, 3)],
            MultiDot => [F(side, 2), F(2, 3), F(3, 2)],
            _ => throw new InvalidDataException("Unknown contraction probe.")
        };
        var op = new DenseContraction(kind.Operation, kind.Operation == CrossProduct ? kind.LeadingAxis ? 0 : -1 : null);
        return new(inputs, [new(op, [.. Enumerable.Range(0, inputs.Length)])], [inputs.Length], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int side, int seed)
    {
        var op = (DenseContraction)program.Steps[0].Operation;
        var values = Enumerable.Range(0, program.InputCount).Select(j =>
            Enumerable.Range(0, program.Values[j].Bytes / sizeof(float))
                .Select(i => ((seed + i * (3 + j) + j * 7) % 17 - 8) * .125f).ToArray()).ToArray();
        var output = new float[program.Values[^1].Bytes / sizeof(float)];
        var a = values[0];
        var b = values[1];
        switch (op.Kind)
        {
            case CrossProduct:
                int Slot(int row, int i) => op.Axis == 0 ? i * side + row : row * 3 + i;
                for (int row = 0; row < side; ++row)
                for (int i = 0; i < 3; ++i)
                {
                    int j = Slot(row, (i + 1) % 3), k = Slot(row, (i + 2) % 3);
                    output[Slot(row, i)] = a[j] * b[k] - a[k] * b[j];
                }
                break;
            case KroneckerProduct:
                for (int i = 0; i < output.Length; ++i)
                {
                    int row = i / (2 * side), col = i % (2 * side);
                    output[i] = a[row / 2 * side + col / 2] * b[row % 2 * 2 + col % 2];
                }
                break;
            case BilinearProduct:
            case MultiDot:
                for (int row = 0; row < side; ++row)
                for (int col = 0; col < 2; ++col)
                {
                    float sum = values.Length == 4 ? values[3][col] : 0;
                    for (int j = 0; j < 2; ++j)
                    for (int k = 0; k < 3; ++k)
                        sum += op.Kind == MultiDot
                            ? a[row * 2 + j] * b[j * 3 + k] * values[2][k * 2 + col]
                            : a[row * 2 + j] * values[2][col * 6 + j * 3 + k] * b[row * 3 + k];
                    output[row * 2 + col] = sum;
                }
                break;
            default: throw new InvalidDataException("Unknown contraction probe.");
        }
        return (Array.ConvertAll(values, Bytes), Bytes(output));

        static byte[] Bytes(float[] items) => MemoryMarshal.AsBytes(items.AsSpan()).ToArray();
    }
}
