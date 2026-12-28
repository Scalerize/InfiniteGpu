using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class UnpoolProbe
{
    internal static TensorRegion Build(ProbeKind kind, int side)
    {
        int rank = kind.SpatialRank == 3 ? 3 : 2;
        long[] source = rank == 3 ? [1, 2, 1, 1, side] : [1, 2, 1, side];
        long[] kernel = rank == 3 ? [1, 1, 2] : [1, 2];
        long[] output = rank == 3 ? [1, 1, 2 * side] : [1, 2 * side];
        var op = kind.ChannelIndices ? new MaxUnpooling(output) : new MaxUnpooling(
            new Pooling(OperationKind.MaxPool, kernel, kernel, [], []));
        return new([new(ScalarType.Float32, source), new(ScalarType.Int64, source)], [new(op, [0, 1])], [2], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int side, int seed)
    {
        var op = (MaxUnpooling)program.Steps[0].Operation;
        var samples = new float[2 * side];
        var indices = new long[2 * side];
        var target = new float[4 * side];
        for (int i = 0; i < samples.Length; ++i)
        {
            int position = 2 * i + ((seed ^ i) & 1);
            samples[i] = ((seed % 13 + i) % 17 - 8) * .125f;
            indices[i] = op.GlobalIndices ? position : position % (2 * side);
            target[position] = samples[i];
        }
        return ([MemoryMarshal.AsBytes(samples.AsSpan()).ToArray(), MemoryMarshal.AsBytes(indices.AsSpan()).ToArray()],
            MemoryMarshal.AsBytes(target.AsSpan()).ToArray());
    }
}
