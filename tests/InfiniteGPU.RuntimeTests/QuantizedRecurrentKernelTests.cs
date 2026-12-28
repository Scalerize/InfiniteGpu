using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Xunit;
using Xunit.Abstractions;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class QuantizedRecurrentKernelTests(ITestOutputHelper log)
{
    private static TensorSpec F(params long[] shape) => new(ScalarType.Float32,shape);
    private static byte[] Bytes(float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();

    [Fact]
    public void AdjacentStateAndHiddenShareWorkspaceOnlyWithTheSameFourInputs()
    {
        const int rows = 3, h = 17;
        TensorSpec[] types = [F(rows,4*h),F(rows,4*h),F(rows,h),F(rows,h)];
        RegionStep hidden = new(new MatrixRoutine(MatrixFunction.LstmCell),[0,1,2,3]);
        RegionStep state = new(new MatrixRoutine(MatrixFunction.LstmCell,1),[0,1,2,3]);
        var program = new Region(types,[hidden,state],[4,5],1<<20);
        Assert.True(program.SharesQuantizedCell(1));
        Assert.False(program.SharesQuantizedCell(0));
        Assert.False(program.SharesQuantizedCell(2));
        long bytes = program.Values.Sum(s => (long)s.Bytes) + h*sizeof(float);
        Assert.Equal(bytes,program.TensorBytes);
        Assert.Throws<InvalidDataException>(() => new Region(types,[hidden,state],[4,5],bytes-1));
        var crossed = new Region(types,[hidden,state with { Inputs = [0,1,3,2] }],[4,5],1<<20);
        Assert.False(crossed.SharesQuantizedCell(1));
        Assert.Equal(bytes+h*sizeof(float),crossed.TensorBytes);
        var random = new Random(17);
        byte[][] data = [..types.Select(s => Bytes([..Enumerable.Range(0,s.Bytes/4).Select(_ => random.NextSingle()-.5f)]))];
        var both = RegionRuntime.ManagedOnly.Execute(program,data,default,default).Tensors;
        foreach (int i in new[]{0,1})
        {
            var single = new Region(types,[i == 0 ? hidden : state],[4],1<<20);
            var expected = RegionRuntime.ManagedOnly.Execute(single,data,default,default).Tensors;
            Assert.Equal(Assert.Single(expected),both[i]);
        }
    }

    [Fact]
    public void RowAssemblyPreservesNonzeroOffsetsSignsAndIndependentResultBuffers()
    {
        TensorSpec[] types = [F(3,3,5),F(3,5),F(3,5)];
        RegionStep[] steps =
        [
            new(new SliceOperation(3,[1],[2],[0],[1],true),[0]),
            new(new MatrixRoutine(MatrixFunction.ReluCell),[3,1,2]),
            new(new AxisOperation(OperationKind.Stack,0),[3,4]),
            new(new AxisOperation(OperationKind.Concat,0),[4,3]),
            new(new SliceOperation(2,[3],[6],[0],[1]),[6])
        ];
        float[] x = [..Enumerable.Range(-18,45).Select(i => (float)i)];
        x[17] = -0f;
        var source = Bytes(x);
        var program = new Region(types,steps,[5,6,7],1<<20);
        var outputs = RegionRuntime.ManagedOnly.Execute(program,[source,new byte[60],new byte[60]],default,default).Tensors;
        Assert.True(source.AsSpan(60,60).SequenceEqual(outputs[0].AsSpan(0,60)));
        Assert.True(source.AsSpan(60,60).SequenceEqual(outputs[1].AsSpan(60,60)));
        Assert.True(source.AsSpan(60,60).SequenceEqual(outputs[2]));
        outputs[2][0] ^= 1;
        Assert.True(source.AsSpan(60,60).SequenceEqual(outputs[0].AsSpan(0,60)));
        Assert.True(source.AsSpan(60,60).SequenceEqual(outputs[1].AsSpan(60,60)));
    }

    [Fact]
    public void SignedColumnOffsetsAndSaturationProofIncludeVectorTails()
    {
        foreach (int width in new[]{1,3,7,16,31,32,63,64,65,257,1027})
        {
            sbyte[] values = [..Enumerable.Range(0,width).Select(i => (sbyte)((73*i)%129-64))];
            int correction = values.Sum(q => q+13);
            foreach (bool vectorize in new[]{false,true})
            {
                ManagedLinearAlgebra.ValidateByteColumns(width,values,[0f],[correction],-13,default,vectorize);
                Assert.Throws<InvalidDataException>(() => ManagedLinearAlgebra.ValidateByteColumns(
                    width,values,[0f],[correction+1],-13,default,vectorize));
            }
            if (width < 2) continue;
            foreach (int sign in new[]{-1,1})
            {
                Array.Clear(values);
                values[0] = (sbyte)(sign*65);
                values[^1] = (sbyte)(sign*63);
                ManagedLinearAlgebra.ValidateByteColumns(width,values,[0f],[sign*128],0,default);
                values[^1] = (sbyte)(sign*64);
                Assert.Throws<InvalidDataException>(() => ManagedLinearAlgebra.ValidateByteColumns(
                    width,values,[0f],[sign*129],0,default));
            }
        }
    }

    [Theory]
    [InlineData(1,1)]
    [InlineData(1,7)]
    [InlineData(1,64)]
    [InlineData(3,127)]
    [InlineData(16,256)]
    [InlineData(2,1025)]
    public void ProjectedGatesAgreeWithIndependentScalarAndSingleOutputKernels(int rows,int width)
    {
        int length = rows*width;
        var random = new Random(113+width);
        float[] Values(int count) => [..Enumerable.Range(0,count).Select(_ => 6*random.NextSingle()-3)];
        var previous = Values(length);
        foreach (bool lstm in new[]{true,false})
        {
            int gates = lstm ? 4 : 3;
            var input = Values(gates*length);
            var recurrent = Values(gates*length);
            var left = F(rows,gates*width);
            var right = F(rows,width);
            var operation = new MatrixRoutine(lstm ? MatrixFunction.LstmCell : MatrixFunction.GruCell);
            var state = new MatrixRoutine(MatrixFunction.LstmCell,1);
            var shape = new MatrixLayout(operation,lstm ? [left,left,right,right] : [left,left,right]);
            ReadOnlyMemory<byte>[] data = lstm ? [Bytes(input),Bytes(recurrent),Bytes(previous),Bytes(previous)] :
                [Bytes(input),Bytes(recurrent),Bytes(previous)];
            var y = new byte[4*length];
            byte[] c = lstm ? new byte[4*length] : [];
            var h = new float[length];
            var cell = new float[length];
            var separate = new byte[y.Length];
            var second = new byte[c.Length];

            void Independent()
            {
                static float Gate(float v) => 1/(1+MathF.Exp(-v));
                for (int j = 0; j < length; ++j)
                {
                    int i = j/width * gates * width + j%width;
                    float a = Gate(input[i]+recurrent[i]);
                    float b = Gate(input[i+width]+recurrent[i+width]);
                    i += 2*width;
                    if (lstm)
                    {
                        cell[j] = a*MathF.Tanh(input[i]+recurrent[i])+b*previous[j];
                        h[j] = MathF.Tanh(cell[j])*Gate(input[i+width]+recurrent[i+width]);
                    }
                    else
                    {
                        float candidate = MathF.Tanh(input[i]+a*recurrent[i]);
                        h[j] = candidate + b*(previous[j]-candidate);
                    }
                }
            }

            void One() => ManagedLinearAlgebra.CellGates(operation,shape,data,y,default,c);
            void Two()
            {
                ManagedLinearAlgebra.CellGates(operation,shape,data,separate,default);
                if (lstm) ManagedLinearAlgebra.CellGates(state,shape,data,second,default);
            }
            double scalar = Median(Independent,length), two = Median(Two,length), one = Median(One,length);
            Assert.Equal(separate,y);
            Assert.Equal(second,c);
            for (int i = 0; i < length; ++i)
            {
                Assert.InRange(MathF.Abs(h[i]-BitConverter.ToSingle(y,4*i)),0,2e-6f);
                if (lstm) Assert.InRange(MathF.Abs(cell[i]-BitConverter.ToSingle(c,4*i)),0,2e-6f);
            }
            log.WriteLine($"{operation.Function} B={rows} H={width} ns/output lane scalar={scalar:F2} " +
                $"separate={two:F2} grouped={one:F2} CPU={RuntimeInformation.ProcessArchitecture} " +
                $"lanes={Vector<float>.Count} 128={Vector128.IsHardwareAccelerated} " +
                $"256={Vector256.IsHardwareAccelerated} 512={Vector512.IsHardwareAccelerated}");
        }
    }

    private static double Median(Action run,int size)
    {
        int iterations = Math.Clamp(32768 / size,4,256);
        for (int i = 0; i < 8; ++i) run();
        Span<double> elapsed = stackalloc double[5];
        for (int i = 0; i < elapsed.Length; ++i)
        {
            long start = Stopwatch.GetTimestamp();
            for (int j = 0; j < iterations; ++j) run();
            elapsed[i] = Stopwatch.GetElapsedTime(start).TotalNanoseconds / (iterations*size);
        }
        elapsed.Sort();
        return elapsed[2];
    }
}
