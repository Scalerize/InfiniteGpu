using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class SquareMatrixProbe
{
    internal static TensorRegion Build(ProbeKind key, int side)
    {
        PortableOperation operation = key.Operation switch
        {
            OperationKind.Det => new TensorOperation(OperationKind.Det),
            OperationKind.LinearAlgebra => new MatrixRoutine(MatrixFunction.Inverse),
            OperationKind.Fourier => new FourierTransform(Spectrum.Real, FourierScale.ByLength, true, [2], [2]),
            _ => new MatrixPower(key.MatrixIdentity ? 0 : 5)
        };
        // A batch of small, independently invertible matrices keeps the probe bounded.
        return new([new(ScalarType.Float32, [Math.Clamp(side, 1, 128), 2, 2])],
            [new(operation, [0])], [1], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int seed)
    {
        var input = new float[program.Values[0].Bytes / sizeof(float)];
        var expected = new float[program.Values[1].Bytes / sizeof(float)];
        for (int i = 0, offset = 0; i < input.Length; i += 4)
        {
            float a = ((i + seed % 7) % 7 - 3) * .25f, b = 1, c = .5f, d = (i % 3 - 1) * .5f;
            if (program.Steps[0].Operation is MatrixRoutine) { a += 3; d += 2; }
            input[i] = a;
            input[i + 1] = b;
            input[i + 2] = c;
            input[i + 3] = d;
            if (program.Steps[0].Operation is MatrixPower power)
            {
                float e = 1, f = 0, g = 0, h = 1;
                for (int j = 0; j < power.Exponent; ++j)
                    (e, f, g, h) = (e * a + f * c, e * b + f * d, g * a + h * c, g * b + h * d);
                expected[offset++] = e;
                expected[offset++] = f;
                expected[offset++] = g;
                expected[offset++] = h;
            }
            else if (program.Steps[0].Operation is MatrixRoutine)
            {
                float det = a * d - b * c;
                expected[offset++] = d / det;
                expected[offset++] = -b / det;
                expected[offset++] = -c / det;
                expected[offset++] = a / det;
            }
            else if (program.Steps[0].Operation is FourierTransform)
            {
                expected[offset++] = (a + b) * .5f;
                expected[offset++] = (a - b) * .5f;
                expected[offset++] = (c + d) * .5f;
                expected[offset++] = (c - d) * .5f;
            }
            else expected[offset++] = a * d - b * c;
        }
        return ([MemoryMarshal.AsBytes(input.AsSpan()).ToArray()], MemoryMarshal.AsBytes(expected.AsSpan()).ToArray());
    }
}
