using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class MarginProbe
{
    internal static TensorRegion Build(OperationKind kind, int side)
    {
        bool multi = kind == OperationKind.MarginTargets;
        var op = new MarginObjective(kind, LossReduction.None, multi);
        var scores = new TensorSpec(ScalarType.Float32, [side, 4]);
        var labels = new TensorSpec(ScalarType.Int64, multi ? [side, 4] : [side]);
        return op.Gradient
            ? new([new(ScalarType.Float32, [side]), scores, labels], [new(op, [0, 1, 2])], [3], 1 << 20)
            : new([scores, labels], [new(op, [0, 1])], [2], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(OperationKind kind, int side, int seed)
    {
        bool mask = kind == OperationKind.MarginTargets;
        bool gradient = kind == OperationKind.MarginGradient;
        var scores = new float[side * 4];
        var labels = new long[mask ? side * 4 : side];
        var expected = new float[gradient || mask ? side * 4 : side];
        for (int row = 0; row < side; ++row)
        {
            int target = (row + seed) & 3;
            scores.AsSpan(4 * row, 4).Fill(seed % 7);
            if (mask)
            {
                labels.AsSpan(4 * row, 4).Fill(-1);
                labels[4 * row] = target;
                expected[4 * row + target] = 1;
            }
            else
            {
                labels[row] = target;
                if (gradient)
                {
                    expected.AsSpan(4 * row, 4).Fill(.5f);
                    expected[4 * row + target] = -1.5f;
                }
                else expected[row] = .75f;
            }
        }
        byte[] input = MemoryMarshal.AsBytes(scores.AsSpan()).ToArray();
        byte[] classes = MemoryMarshal.AsBytes(labels.AsSpan()).ToArray();
        byte[] output = MemoryMarshal.AsBytes(expected.AsSpan()).ToArray();
        if (!gradient) return ([input, classes], output);
        var upstream = new float[side];
        upstream.AsSpan().Fill(2f);
        return ([MemoryMarshal.AsBytes(upstream.AsSpan()).ToArray(), input, classes], output);
    }
}
