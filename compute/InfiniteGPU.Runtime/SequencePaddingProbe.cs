using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class SequencePaddingProbe
{
    internal static TensorRegion Build(ProbeKind kind, int side)
    {
        double value = kind.Type == ScalarType.Int64 ? -3 : -.25;
        return new([new(kind.Type, [side, 2]), new(kind.Type, [side / 2, 2])],
            [new(new SequencePadding(kind.BatchFirst, kind.LeftPadding, value), [0, 1])], [2], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int side, int seed)
    {
        var op = (SequencePadding)program.Steps[0].Operation;
        byte[][] data = [new byte[program.Values[0].Bytes], new byte[program.Values[1].Bytes]];
        var result = new byte[program.Values[2].Bytes];
        bool wide = program.Values[0].Type == ScalarType.Int64;
        if (wide) MemoryMarshal.Cast<byte, long>(result).Fill((long)op.Value);
        else MemoryMarshal.Cast<byte, float>(result).Fill((float)op.Value);
        for (int batch = 0; batch < 2; ++batch)
        {
            int length = side >> batch;
            for (int t = 0; t < length; ++t)
            for (int j = 0; j < 2; ++j)
            {
                int token = t + (op.Left ? side - length : 0);
                int index = t * 2 + j;
                int output = (op.BatchFirst ? batch * side + token : token * 2 + batch) * 2 + j;
                long n = ((long)seed + index + 3 * batch) % 17;
                if (wide)
                    MemoryMarshal.Cast<byte, long>(data[batch])[index] = MemoryMarshal.Cast<byte, long>(result)[output] =
                        (1L << 55) + n;
                else
                    MemoryMarshal.Cast<byte, float>(data[batch])[index] = MemoryMarshal.Cast<byte, float>(result)[output] =
                        n * .125f;
            }
        }
        return (data, result);
    }
}
