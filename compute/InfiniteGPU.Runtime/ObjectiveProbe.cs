using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class ObjectiveProbe
{
    internal static bool Supports(OperationKind kind) => ProbabilityLoss.Supports(kind) ||
        kind is OperationKind.PReluGradient or OperationKind.PReluSlopeGradient or OperationKind.LogSigmoidBuffer;

    internal static TensorRegion Build(OperationKind kind, int side)
    {
        PortableOperation operation = ProbabilityLoss.Supports(kind) ?
            new ProbabilityLoss(kind, LossReduction.None, true) : new TensorOperation(kind);
        int slots = Enumerable.Range(1, 4).Single(operation.Accepts);
        var shape = new TensorSpec(ScalarType.Float32, [side, side]);
        return new([.. Enumerable.Repeat(shape, slots)], [new(operation, [.. Enumerable.Range(0, slots)])],
            [slots], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int seed)
    {
        var op = program.Steps[0].Operation;
        int n = program.Values[0].Bytes / sizeof(float);
        byte[][] data = [.. program.Steps[0].Inputs.Select(_ => new byte[n * sizeof(float)])];
        var expected = new byte[n * sizeof(float)];
        var result = MemoryMarshal.Cast<byte, float>(expected);
        for (int i = 0; i < n; ++i)
        {
            bool positive = ((i + seed) & 1) != 0;
            if (op is ProbabilityLoss loss)
            {
                int slot = loss.Gradient ? 1 : 0;
                float label = positive ? 1f : 0f;
                if (loss.Gradient) Set(0, i, 2f);
                Set(slot, i, .5f);
                Set(slot + 1, i, label);
                Set(slot + 2, i, .25f);
                result[i] = loss.Gradient ? 1 - 2 * label : .25f * MathF.Log(2f);
            }
            else if (op.Kind == OperationKind.LogSigmoidBuffer)
            {
                Set(0, i, positive ? 1 : -2);
                result[i] = (float)Math.Exp(positive ? -1 : -2);
            }
            else
            {
                Set(0, i, 2);
                Set(1, i, positive ? 3f : -2f);
                Set(2, i, .25f);
                result[i] = op.Kind == OperationKind.PReluGradient ? positive ? 2 : .5f : positive ? 0 : -4;
            }
        }
        return (data, expected);

        void Set(int slot, int i, float value) => MemoryMarshal.Cast<byte, float>(data[slot])[i] = value;
    }
}
