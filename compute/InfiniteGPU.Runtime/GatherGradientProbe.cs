using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal enum LookupMode { Select, Elements, Table, Padded, Scaled, ScaledPadded }

internal static class GatherGradientProbe
{
    internal static LookupMode Mode(GatherAdjoint op) => op switch
    {
        { Kind: OperationKind.GatherElementsGradient } => LookupMode.Elements,
        { Embedding: false } => LookupMode.Select,
        { PaddingIndex: >= 0, ScaleByFrequency: true } => LookupMode.ScaledPadded,
        { PaddingIndex: >= 0 } => LookupMode.Padded,
        { ScaleByFrequency: true } => LookupMode.Scaled,
        _ => LookupMode.Table
    };

    internal static TensorRegion Build(ProbeKind kind, int side)
    {
        var matrix = new TensorSpec(ScalarType.Float32, [side, side]);
        if (kind.Lookup == LookupMode.Elements)
            return new([matrix, matrix, new(ScalarType.Int64, [side, side])],
                [new(GatherAdjoint.Elements(1), [0, 1, 2])], [3], 1 << 20);
        if (kind.Lookup == LookupMode.Select)
            return new([matrix, new(ScalarType.Int64, [side])],
                [new(GatherAdjoint.Select(1, [side, side]), [0, 1])], [2], 1 << 20);
        int padding = kind.Lookup is LookupMode.Padded or LookupMode.ScaledPadded ? 0 : -1;
        var op = GatherAdjoint.Table(side, side, padding, kind.Lookup is LookupMode.Scaled or LookupMode.ScaledPadded);
        return new([new(ScalarType.Float32, [2, side / 2, side]), new(ScalarType.Int64, [2, side / 2])],
            [new(op, [0, 1])], [2], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion region, int seed, int side)
    {
        var op = (GatherAdjoint)region.Steps[0].Operation;
        byte[][] data = [.. region.Values.Take(region.InputCount).Select(spec => new byte[spec.Bytes])];
        var gradient = MemoryMarshal.Cast<byte, float>(data[0]);
        var indices = MemoryMarshal.Cast<byte, long>(data[op.Indices]);
        var result = new byte[region.Values[^1].Bytes];
        var expected = MemoryMarshal.Cast<byte, float>(result);
        for (int i = 0; i < indices.Length; ++i)
            indices[i] = (i % side + i / side) % (side / 2);
        for (int i = 0; i < gradient.Length; ++i)
        {
            gradient[i] = ((seed + i * 7) % 31 - 15) * .125f;
            int row = i / side, col = i % side;
            int position = (int)indices[op.Embedding ? row : op.Indices == 1 ? col : i];
            if (position == op.PaddingIndex) continue;
            int output = op.Embedding ? position * side + col : row * side + position;
            // Every referenced table entry occurs exactly twice in both probe sizes.
            expected[output] += op.ScaleByFrequency ? gradient[i] * .5f : gradient[i];
        }
        return (data, result);
    }
}
