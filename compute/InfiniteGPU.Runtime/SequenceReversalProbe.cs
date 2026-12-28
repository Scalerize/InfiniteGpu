using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class SequenceReversalProbe
{
    internal static TensorRegion Build(ProbeKind kind, int side)
    {
        long[] shape = kind.BatchFirst ? [4, side, 2] : [side, 4, 2];
        return new([new(kind.Type, shape), new(ScalarType.Int64, [4])],
            [new(new SequenceReversal(kind.BatchFirst), [0, 1])], [2], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int side, int seed)
    {
        var op = (SequenceReversal)program.Steps[0].Operation;
        long[] lengths = [0, 1, side / 2, side];
        var input = new byte[program.Values[0].Bytes];
        var output = new byte[input.Length];
        for (int batch = 0; batch < lengths.Length; ++batch)
        for (int t = 0; t < side; ++t)
        for (int c = 0; c < 2; ++c)
        {
            int length = (int)lengths[batch];
            int i = Offset(t);
            int j = Offset(t < length ? length - 1 - t : t);
            long n = ((long)seed + i * 31L) % 521;
            if (program.Values[0].Type == ScalarType.Int64)
                MemoryMarshal.Cast<byte, long>(input)[i] = MemoryMarshal.Cast<byte, long>(output)[j] = (1L << 55) + n;
            else
                MemoryMarshal.Cast<byte, float>(input)[i] = MemoryMarshal.Cast<byte, float>(output)[j] = n * .125f;

            int Offset(int index) => 2 * (op.BatchFirst ? batch * side + index : index * lengths.Length + batch) + c;
        }
        return ([input, MemoryMarshal.AsBytes(lengths.AsSpan()).ToArray()], output);
    }
}
