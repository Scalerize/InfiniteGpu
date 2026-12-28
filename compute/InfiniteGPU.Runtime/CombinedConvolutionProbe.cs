using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class CombinedConvolutionProbe
{
    internal static TensorRegion Build(int mode, int side)
    {
        var op = new ConvolutionCombination(new(2, 1, true, [1,1], [0,0], [1,1]), mode == 2, mode == 1 ? .5f : null);
        TensorSpec rows = new(ScalarType.Float32,[1,1,2,side]);
        TensorSpec weight = new(ScalarType.Float32,[1,1,1,1]);
        TensorSpec bias = new(ScalarType.Float32,[1]);
        TensorSpec[] inputs = mode switch { 0 => [rows,weight,bias], 1 => [rows,weight,bias,rows], _ => [rows,weight,bias,rows,weight] };
        return new(inputs, [new(op, [.. Enumerable.Range(0, inputs.Length)])], [inputs.Length], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(int mode, int side, int seed)
    {
        static byte[] Raw(float[] row) => MemoryMarshal.AsBytes(row.AsSpan()).ToArray();
        float[] x = [.. Enumerable.Range(0, side * 2).Select(i => (float)((i + seed % 9) % 9 - 4))];
        float[] y = [.. x.Select(v => v + 1)];
        List<byte[]> inputs = [Raw(x), Raw([2]), Raw([-1])];
        if (mode > 0) inputs.Add(Raw(y));
        if (mode == 2) inputs.Add(Raw([-3]));
        return ([.. inputs], Raw([.. x.Select((v,i) => mode switch
        {
            0 => MathF.Max(0, 2 * v - 1),
            1 => MathF.Max(0, 2 * v - 1 + .5f * y[i]),
            _ => 2 * v - 1 - 3 * y[i]
        })]));
    }
}
