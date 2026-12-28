using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

public sealed partial class RegionCalibration
{
    /// <summary>
    /// Independent evidence for one complete MatMul → column bias → ReLU graph on the given target.
    /// The run includes transfers. This does not grant capabilities for other shapes or operators.
    /// </summary>
    public static RegionMeasurement MeasureMatrixChain(RegionHardware device, ExecutionPolicy policy, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(device);
        ArgumentOutOfRangeException.ThrowIfNegative(device.AvailableBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(device.WorkspaceBytes);
        if (!RegionPlanner.Allowed(device.Backend.Target, policy))
            throw new RegionUnavailableException(device.Backend.Target);
        return Test(device, new(OperationKind.MatMul, ScalarType.Float32), MatrixChain.Program,
            MatrixChain.Data, ct, exact: true);
    }

    private static class MatrixChain
    {
        private const int Rows = 24, Inner = 16, Columns = 32;
        internal static readonly TensorRegion Program = new(
            [new(ScalarType.Float32, [Rows, Inner]), new(ScalarType.Float32, [Inner, Columns]),
                new(ScalarType.Float32, [Columns])],
            [new(new TensorOperation(OperationKind.MatMul), [0, 1]),
                new(new TensorOperation(OperationKind.Add), [3, 2]),
                new(new TensorOperation(OperationKind.Relu), [4])], [5], 64 << 10);

        internal static (byte[][] Inputs, byte[] Expected) Data(int pass)
        {
            // Signed dyadic inputs keep every operation exact. Large opposite biases in columns
            // zero and one force both ReLU branches even if the remaining columns are near zero.
            byte[][] inputs = [new byte[Rows * Inner * sizeof(float)], new byte[Inner * Columns * sizeof(float)],
                new byte[Columns * sizeof(float)]];
            var x = MemoryMarshal.Cast<byte, float>(inputs[0]);
            var w = MemoryMarshal.Cast<byte, float>(inputs[1]);
            var bias = MemoryMarshal.Cast<byte, float>(inputs[2]);
            for (int i = 0; i < x.Length; ++i) x[i] = ((i * 3 + pass * 5) % 17 - 8) / 8f;
            for (int i = 0; i < w.Length; ++i) w[i] = ((i * 7 + pass * 3) % 13 - 6) / 8f;
            for (int i = 0; i < bias.Length; ++i) bias[i] = ((i * 11 + pass * 7) % 31 - 15) / 8f;
            bias[0] = -16;
            bias[1] = 16;
            byte[] expected = new byte[Rows * Columns * sizeof(float)];
            var values = MemoryMarshal.Cast<byte, float>(expected);
            for (int row = 0; row < Rows; row++)
            for (int col = 0; col < Columns; col++)
            {
                float sum = 0;
                for (int k = 0; k < Inner; k++) sum += x[row * Inner + k] * w[k * Columns + col];
                values[row * Columns + col] = MathF.Max(0, sum + bias[col]);
            }
            return (inputs, expected);
        }
    }
}
