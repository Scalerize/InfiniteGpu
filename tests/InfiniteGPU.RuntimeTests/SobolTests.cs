using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed class SobolTests
{
    [Theory]
    [InlineData(1,1)]
    [InlineData(31,117)]
    [InlineData(256,4097)]
    public void JumpEqualsEverySuccessiveToggle(int width,int n)
    {
        long[] basis = [.. Enumerable.Range(0,30*width).Select(j => (1L << 29) >> (j%30))];
        long[] x = [.. Enumerable.Range(0,width).Select(i => (long)i)];
        static byte[] Raw(long[] v) => MemoryMarshal.AsBytes(v.AsSpan()).ToArray();
        TensorSpec[] inputs = [new(ScalarType.Int64,[width]),new(ScalarType.Int64,[width,30])];
        var data = new ReadOnlyMemory<byte>[] {Raw(x),Raw(basis)};
        SobolSequence move = new(SobolStep.Advance,width,n,13);
        SobolSequence draw = new(SobolStep.Points,width,n,13);
        var next = new byte[width*8];
        var result = new byte[n*width*4];
        ManagedArithmetic.Run(move,inputs,data,inputs[0],next,default);
        ManagedArithmetic.Run(draw,inputs,data,new(ScalarType.Float32,[n,width]),result,default);
        for (int i = 14; i < 14+n; ++i)
        {
            int k = 0;
            while ((i & (1 << k)) == 0) ++k;
            for (int j = 0; j < width; ++j) x[j] ^= basis[30*j+k];
        }
        Assert.Equal(Raw(x),next);
        Assert.Equal(x.Select(v => (float)v/SobolSequence.Scale),MemoryMarshal.Cast<byte,float>(result)[^width..].ToArray());
    }

    [Fact]
    public void UnqualifiedDirectionTablesAndWrappedRangesAreRejected()
    {
        Assert.Throws<InvalidDataException>(() => new SobolSequence(SobolStep.Initialize,3));
        Assert.Throws<InvalidDataException>(() => new SobolSequence(SobolStep.Points,1,2,(1<<30)-2));
        var op = new SobolSequence(SobolStep.Scramble,1);
        var table = new TensorSpec(ScalarType.Int64,[1,30]);
        var mask = new TensorSpec(ScalarType.Int64,[1,30,30]);
        var bits = new byte[mask.Bytes];
        bits[8] = 1;
        Assert.Throws<InvalidDataException>(() => ManagedArithmetic.Run(op,[table,mask],
            [new byte[table.Bytes],bits],table,new byte[table.Bytes],default));
    }
}
