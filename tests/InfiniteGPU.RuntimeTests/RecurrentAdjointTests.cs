using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class RecurrentAdjointTests
{
    private const int Batch = 2, Features = 3, Hidden = 2;

    private static TensorSpec[] Geometry(int frames)
    {
        static TensorSpec Shape(params long[] dims) => new(ScalarType.Float32,dims);
        var state = Shape(1,Batch,Hidden);
        var bias = Shape(4*Hidden);
        return [Shape(frames,Batch,Features),state,state,Shape(4*Hidden,Features),Shape(4*Hidden,Hidden),
            bias,bias,Shape(frames,Batch,Hidden),state,state];
    }

    private static RegionStep Port(int p) =>
        new(new RecurrentAdjoint(p),[0,1,2,3,4,5,6,7,8,9]);

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void AllSevenPortsMatchFiniteDifferencesWithAnIndependentScalarCell(int frames)
    {
        var specs = Geometry(frames);
        var region = new Region(specs,[..Enumerable.Range(0,7).Select(Port)],[10,11,12,13,14,15,16],1<<20);
        for (int p = 1; p < 7; ++p) Assert.True(region.SharesRecurrentAdjoint(p));
        var graph = ModelProto.Parser.ParseFrom(RegionModel.Compile(region,default)).Graph;
        Assert.Equal(3*frames,graph.Node.Count(node => node.OpType == "Sigmoid"));
        Assert.Single(graph.Node,node => node.OpType == "ReduceSum");

        int position = 1;
        double[][] x = [..specs.Select(spec => Enumerable.Range(0,spec.Bytes/sizeof(float))
            .Select(_ => ((position++ * 17)%37-18)/64d).ToArray())];
        byte[][] data = [..x.Select(v => MemoryMarshal.AsBytes(Array.ConvertAll(v,d => (float)d).AsSpan()).ToArray())];
        var cpu = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        var result = cpu.Execute(region,data,default,default).Tensors;
        Assert.Equal(7,result.Length);
        const double delta = 1e-5;
        for (int p = 0; p < 7; ++p)
        {
            var actual = MemoryMarshal.Cast<byte,float>(result[p]);
            Assert.Equal(x[p].Length,actual.Length);
            for (int i = 0; i < actual.Length; ++i)
            {
                double old = x[p][i];
                x[p][i] = old + delta;
                double right = Objective(x,frames);
                x[p][i] = old - delta;
                double left = Objective(x,frames);
                x[p][i] = old;
                Assert.InRange(Math.Abs(actual[i]-(right-left)/(2*delta)),0,2e-6);
            }
        }
    }

    [Fact]
    public void PartialGroupsAreBoundedAndOtherInputOrdersCannotShareMemory()
    {
        var shapes = Geometry(2);
        var one = new Region(shapes,[Port(2)],[10],1<<20);
        var two = new Region(shapes,[Port(2),Port(5)],[10,11],1<<20);
        Assert.Equal(one.TensorBytes+shapes[5].Bytes,two.TensorBytes);
        Assert.Throws<InvalidDataException>(() =>
            new Region(shapes,[Port(2),Port(5)],[10,11],two.TensorBytes-1));
        var changed = new Region(shapes,[Port(2),Port(5) with {Inputs=[0,1,2,3,4,5,6,7,9,8]}],[10,11],1<<20);
        Assert.False(changed.SharesRecurrentAdjoint(1));
        Assert.Throws<InvalidDataException>(() =>
            new Region(Geometry(RecurrentAdjointLayout.MaximumFrames+1),[Port(2)],[10],1<<20));
        shapes[7] = shapes[0];
        Assert.Throws<InvalidDataException>(() => new Region(shapes,[Port(2)],[10],1<<20));
    }

    private static double Objective(double[][] x,int frames)
    {
        double loss = 0;
        static double Sigmoid(double z) => 1/(1+Math.Exp(-z));
        for (int b = 0; b < Batch; ++b)
        {
            int offset = b*Hidden;
            var h = x[1][offset..(offset+Hidden)];
            var c = x[2][offset..(offset+Hidden)];
            for (int t = 0; t < frames; ++t)
            {
                int row = t*Batch+b;
                var next = new double[Hidden];
                double Gate(int i)
                {
                    double value = x[5][i]+x[6][i];
                    for (int j = 0; j < Features; ++j) value += x[0][row*Features+j]*x[3][i*Features+j];
                    for (int j = 0; j < Hidden; ++j) value += h[j]*x[4][i*Hidden+j];
                    return value;
                }
                for (int i = 0; i < Hidden; ++i)
                {
                    c[i] = Sigmoid(Gate(Hidden+i))*c[i]+Sigmoid(Gate(i))*Math.Tanh(Gate(2*Hidden+i));
                    next[i] = Sigmoid(Gate(3*Hidden+i))*Math.Tanh(c[i]);
                    loss += next[i]*x[7][row*Hidden+i];
                }
                h = next;
            }
            for (int i = 0; i < Hidden; ++i) loss += h[i]*x[8][offset+i]+c[i]*x[9][offset+i];
        }
        return loss;
    }
}
