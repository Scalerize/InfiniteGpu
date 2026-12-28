using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class EmbeddingBagProbe
{
    internal static TensorRegion Gradient(ProbeKind kind, int side)
    {
        var matrix = new TensorSpec(ScalarType.Float32, [side, 4]);
        var ids = new TensorSpec(ScalarType.Int64, [side * 2]);
        var counts = new TensorSpec(ScalarType.Int64, [side]);
        var op = new EmbeddingBagAdjoint(kind.SampleWeights ? null : side, kind.HasBagOffsets);
        if (op.PerSample)
            return new([matrix, matrix, ids, counts, ids], [new(op, [0, 1, 2, 3, 4])], [5], 1 << 20);
        return op.HasOffsets
            ? new([matrix, ids, counts, ids, counts, counts], [new(op, [0, 1, 2, 3, 4, 5])], [6], 1 << 20)
            : new([matrix, ids, ids, counts, counts], [new(op, [0, 1, 2, 3, 4])], [5], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Adjoint(ProbeKind kind, int side, int seed)
    {
        var gradient = new float[side * 4];
        var ids = new long[side * 2];
        for (int i = 0; i < gradient.Length; ++i) gradient[i] = ((seed % 11 + i) % 17 - 8) * .125f;
        for (int i = 0; i < ids.Length; ++i) ids[i] = i / 2;
        byte[] g = MemoryMarshal.AsBytes(gradient.AsSpan()).ToArray();
        byte[] positions = MemoryMarshal.AsBytes(ids.AsSpan()).ToArray();
        byte[] offsets = MemoryMarshal.AsBytes(Enumerable.Range(0, side).Select(i => 2L * i).ToArray().AsSpan()).ToArray();
        if (!kind.SampleWeights)
        {
            var sizes = MemoryMarshal.AsBytes(Enumerable.Repeat(2L, side).ToArray().AsSpan()).ToArray();
            return kind.HasBagOffsets
                ? ([g, positions, offsets, positions, sizes, sizes], g.ToArray())
                : ([g, positions, positions, sizes, sizes], g.ToArray());
        }
        float[] table = [.. Enumerable.Repeat(.5f, gradient.Length)];
        var expected = new float[ids.Length];
        for (int i = 0; i < expected.Length; ++i)
        {
            int j = i / 2 * 4;
            expected[i] = .5f * (gradient[j] + gradient[j + 1] + gradient[j + 2] + gradient[j + 3]);
        }
        return ([g, MemoryMarshal.AsBytes(table.AsSpan()).ToArray(), positions, offsets, positions],
            MemoryMarshal.AsBytes(expected.AsSpan()).ToArray());
    }

    internal static TensorRegion Build(ProbeKind kind, int side) => new(
        [new(ScalarType.Float32, [side, 4]), new(ScalarType.Int64, [2 * side]),
            new(ScalarType.Int64, [side + (kind.IncludeLastOffset ? 1 : 0)])],
        [new(new EmbeddingBag(kind.IncludeLastOffset, kind.BagPort), [0, 1, 2])], [3], 1 << 20);

    internal static (byte[][] Inputs, byte[] Expected) Data(ProbeKind kind, int side, int seed)
    {
        var table = new float[side * 4];
        var tokens = new long[2 * side];
        var offsets = new long[side + (kind.IncludeLastOffset ? 1 : 0)];
        var expected = new byte[side * (kind.BagPort <= 1 ? 16 : 8)];
        for (int i = 0; i < table.Length; ++i) table[i] = ((seed % 11 + i) % 17 - 8) * .125f;
        if (kind.IncludeLastOffset) offsets[side] = tokens.Length;
        for (int row = 0; row < side; ++row)
        {
            int next = (row + 1) % side;
            tokens[2 * row] = row;
            tokens[2 * row + 1] = next;
            offsets[row] = 2 * row;
            if (kind.BagPort == 0)
                for (int d = 0; d < 4; ++d)
                    MemoryMarshal.Cast<byte, float>(expected)[4 * row + d] =
                        (table[4 * row + d] + table[4 * next + d]) / 2;
            else if (kind.BagPort == 1) MemoryMarshal.Cast<byte, long>(expected).Slice(2 * row, 2).Fill(row);
            else MemoryMarshal.Cast<byte, long>(expected)[row] = 2;
        }
        return ([MemoryMarshal.AsBytes(table.AsSpan()).ToArray(), MemoryMarshal.AsBytes(tokens.AsSpan()).ToArray(),
            MemoryMarshal.AsBytes(offsets.AsSpan()).ToArray()], expected);
    }
}
