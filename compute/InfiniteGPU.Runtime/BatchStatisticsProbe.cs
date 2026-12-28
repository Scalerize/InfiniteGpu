using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class BatchStatisticsProbe
{
    internal static TensorRegion Build(ProbeKind kind, int side)
    {
        var x = new TensorSpec(ScalarType.Float32, [2, side, 2]);
        var v = new TensorSpec(ScalarType.Float32, [side]);
        var op = new BatchStatistics(kind.Operation == OperationKind.BatchNormalizationGradient, kind.NormalizationPort, 3,
            kind.BatchUpdates ? .75f : null);
        if (kind.BatchUpdates)
            return new([x, v, v, v, v], [new(op, [0, 1, 2, 3, 4])], [5], 1 << 20);
        return op.Backward
            ? new([x, x, v, v, v], [new(op, [0, 1, 2, 3, 4])], [5], 1 << 20)
            : new([x, v, v], [new(op, [0, 1, 2])], [3], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(ProbeKind kind, int side, int seed)
    {
        static byte[] Raw(float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
        bool gradient = kind.Operation == OperationKind.BatchNormalizationGradient;
        var x = new float[side * 4];
        var upstream = new float[x.Length];
        var expected = new float[x.Length];
        var center = new float[side];
        for (int i = 0; i < side; ++i) center[i] = (i + seed % 13) % 17 - 8;
        for (int i = 0; i < x.Length; ++i)
        {
            int sign = (i & 1) == 0 ? -1 : 1;
            x[i] = center[i / 2 % side] + sign;
            upstream[i] = 2 + sign;
            expected[i] = gradient ? sign * .75f : sign - 1;
        }
        byte[] weight = Raw([.. Enumerable.Repeat(2f, side)]);
        byte[] mean = Raw(center), inverse = Raw([.. Enumerable.Repeat(.5f, side)]);
        byte[] first = Raw(expected);
        if (gradient)
            return ([Raw(upstream), Raw(x), weight, mean, inverse],
                kind.NormalizationPort switch { 0 => first, 1 => weight, _ => Raw([.. Enumerable.Repeat(8f, side)]) });
        if (kind.BatchUpdates)
        {
            byte[] baseline = Raw([.. Enumerable.Repeat(4f, side)]);
            return ([Raw(x), weight, Raw([.. Enumerable.Repeat(-1f, side)]), baseline, (byte[])baseline.Clone()],
                kind.NormalizationPort switch
                {
                    0 => first, 1 => mean, 2 => inverse,
                    3 => Raw([.. center.Select(c => .75f * c + 1f)]), _ => weight
                });
        }
        return ([Raw(x), weight, Raw([.. Enumerable.Repeat(-1f, side)])],
            kind.NormalizationPort switch { 0 => first, 1 => mean, _ => inverse });
    }
}
