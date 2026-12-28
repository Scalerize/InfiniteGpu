using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class RecurrentAdjointProbe
{
    internal static TensorRegion Build(int port, int side)
    {
        int batch = Math.Min(16,side);
        TensorSpec sequence = new(ScalarType.Float32,[2,batch,1]);
        TensorSpec state = new(ScalarType.Float32,[1,batch,1]);
        TensorSpec weight = new(ScalarType.Float32,[4,1]);
        TensorSpec bias = new(ScalarType.Float32,[4]);
        return new([sequence,state,state,weight,weight,bias,bias,sequence,state,state],
            [new(new RecurrentAdjoint(port),[.. Enumerable.Range(0,10)])],[10],1<<20);
    }

    // Zero pre-activations, unit sequence gradient. Thus dc at times two
    // and one is 1/2 and 3/4. Only the candidate gate has a nonzero derivative.
    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program,int seed)
    {
        int p = ((RecurrentAdjoint)program.Steps[0].Operation).Projection;
        float value = 2 + (seed&1);
        int batch = (int)program.Values[0].Dimensions[1];
        var data = program.Values.Take(10).Select(spec => new byte[spec.Bytes]).ToArray();
        MemoryMarshal.Cast<byte,float>(data[0]).Fill(value);
        MemoryMarshal.Cast<byte,float>(data[1]).Fill(3f);
        MemoryMarshal.Cast<byte,float>(data[7]).Fill(1f);
        byte[] expected = new byte[program.Values[p].Bytes];
        var output = MemoryMarshal.Cast<byte,float>(expected);
        if (p == 2) output.Fill(.375f);
        if (p >= 3)
            output[2] = batch * (p == 3 ? .625f*value : p == 4 ? .375f*3 : .625f);
        return (data,expected);
    }
}
