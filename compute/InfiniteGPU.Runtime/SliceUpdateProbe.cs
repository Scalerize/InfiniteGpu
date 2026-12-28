using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class SliceUpdateProbe
{
    internal static TensorRegion Build(ProbeKind kind, int side)
    {
        var shape = new long[] { 2, side, 2 };
        var slice = kind.SingleRow ? new SliceOperation(3, [1], [2], [1], [1], true)
            : new SliceOperation(3, [1], [side], [1], [2]);
        var op = new SliceUpdate(slice, shape, kind.Operation == OperationKind.SliceGradient);
        var source = new TensorSpec(ScalarType.Float32, slice.OutputShape(shape));
        return op.ZeroBase
            ? new([source], [new(op, [0])], [1], 1 << 20)
            : new([new(ScalarType.Float32, shape), source], [new(op, [0, 1])], [2], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int side, int seed)
    {
        var op = (SliceUpdate)program.Steps[0].Operation;
        var source = new float[program.Values[program.InputCount - 1].Bytes / sizeof(float)];
        var expected = new float[4 * side];
        if (!op.ZeroBase) Array.Fill(expected, -2f);
        var before = Bytes(expected);
        int next = 0;
        for (int batch = 0; batch < 2; ++batch)
        for (int row = 1; row < side; row += op.Selection.RemoveAxis ? side : 2)
        for (int i = 0; i < 2; ++i)
            expected[(batch * side + row) * 2 + i] = source[next++] = (batch * 17 + row + i + seed) % 31;
        return (op.ZeroBase ? [Bytes(source)] : [before, Bytes(source)], Bytes(expected));

        static byte[] Bytes(float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    }
}
