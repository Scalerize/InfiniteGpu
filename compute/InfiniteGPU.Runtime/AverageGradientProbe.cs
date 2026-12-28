using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal enum AverageMode { Fixed, Edge, Global }

internal static class AverageGradientProbe
{
    internal static TensorRegion Build(ProbeKind kind, int side)
    {
        int rank = kind.SpatialRank;
        long[] source = rank == 2 ? [1, 1, side, side] : [1, 1, 2, side / 2, side];
        long[] kernel = [.. Enumerable.Repeat(2L, rank)];
        long[] pad = [.. Enumerable.Repeat(kind.Average == AverageMode.Edge ? 1L : 0L, rank)];
        Pooling? windows = kind.Average == AverageMode.Global ? null :
            new(OperationKind.AveragePool, kernel, kernel, pad, []);
        long[] result = windows?.OutputShape(source) ?? [.. Enumerable.Repeat(1L, rank + 2)];
        return new([new(ScalarType.Float32, result), new(ScalarType.Float32, source)],
            [new(new AveragePoolAdjoint(rank, windows), [0, 1])], [2], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion region, int seed)
    {
        var op = (AveragePoolAdjoint)region.Steps[0].Operation;
        byte[][] data = [new byte[region.Values[0].Bytes], new byte[region.Values[1].Bytes]];
        var slope = MemoryMarshal.Cast<byte, float>(data[0]);
        var source = MemoryMarshal.Cast<byte, float>(data[1]);
        var result = new byte[region.Values[1].Bytes];
        var expected = MemoryMarshal.Cast<byte, float>(result);
        for (int i = 0; i < slope.Length; ++i) slope[i] = ((seed + i * 7) % 31 - 15) * .125f;
        for (int i = 0; i < source.Length; ++i)
        {
            source[i] = (i % 5 - 2) * .25f;
            // The samples use disjoint windows. Find the unique parent
            // coordinate for each input and count the occupied cells.
            int remaining = i, index = 0, stride = 1, divisor = 1;
            for (int axis = op.SpatialRank + 1; axis >= 2; --axis)
            {
                int size = (int)region.Values[1].Dimensions[axis];
                int cell = remaining % size;
                remaining /= size;
                int target = op.Global ? 0 : (cell + (op.ExcludePadding ? 1 : 0)) / 2;
                index += target * stride;
                stride *= (int)region.Values[0].Dimensions[axis];
                divisor *= op.Global ? size : op.ExcludePadding && (cell == 0 || cell == size - 1) ? 1 : 2;
            }
            expected[i] = slope[index] / divisor;
        }
        return (data, result);
    }
}
