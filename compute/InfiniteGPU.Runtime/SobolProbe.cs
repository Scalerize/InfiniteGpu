using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class SobolProbe
{
    internal static ProbeKind Kind(SobolStep step) => new(OperationKind.SobolSequence, ScalarType.Int64,
        step == SobolStep.Points ? ScalarType.Float32 : ScalarType.Int64) { Sobol = step };

    internal static TensorRegion Build(SobolStep step,int side)
    {
        var table = new TensorSpec(ScalarType.Int64,[1,30]);
        var x = new TensorSpec(ScalarType.Int64,[1]);
        TensorSpec[] operands = step switch
        {
            SobolStep.Initialize => [table],
            SobolStep.Scramble => [table,new(ScalarType.Int64,[1,30,30])],
            _ => [x,table]
        };
        var op = new SobolSequence(step,1, step is SobolStep.Points or SobolStep.Advance ? side : 0);
        return new(operands,[new(op,[.. Enumerable.Range(0,operands.Length)])],[operands.Length],1<<20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(SobolStep step, int side, int seed)
    {
        long[] row = [.. Enumerable.Range(0,30).Select(i => 1L << (29-i))];
        var table = MemoryMarshal.AsBytes(row.AsSpan()).ToArray();
        if (step == SobolStep.Initialize) return ([new byte[table.Length]],table);
        if (step == SobolStep.Scramble)
        {
            var bits = new long[900];
            bits[30] = 1;
            row[0] += 1 << 28;
            return ([table, MemoryMarshal.AsBytes(bits.AsSpan()).ToArray()],MemoryMarshal.AsBytes(row.AsSpan()).ToArray());
        }
        long shift = seed & 3;
        byte[][] data = [BitConverter.GetBytes(shift),table];
        var points = new float[side];
        long last = shift;
        for (int i = 1; i <= side; ++i)
        {
            last = shift;
            for (int j = 0; j < 30; ++j)
                if (((i >> j) & 1) != ((i >> (j+1)) & 1)) last ^= row[j];
            points[i-1] = (float)last / (1<<30);
        }
        return (data, step == SobolStep.Advance ? BitConverter.GetBytes(last) :
            MemoryMarshal.AsBytes(points.AsSpan()).ToArray());
    }
}
