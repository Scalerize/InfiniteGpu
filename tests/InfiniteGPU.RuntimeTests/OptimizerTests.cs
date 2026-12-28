using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class OptimizerTests
{
    private static readonly RegionRuntime Cpu = new([OrtRegionBackend.Cpu(1)]);

    [Fact]
    public void ParametersGradientsMomentsAndStepCountersMatchIndependentUpdates()
    {
        var cases = ProbeKind.All().Where(p => p.Update != null).ToArray();
        Assert.Equal(33, cases.Distinct().Count());
        foreach (var key in cases)
        {
            var sample = new CalibrationProbe(key, 7);
            var (input, expected) = sample.Data(17);
            var region = sample.Program;
            Assert.Equal(key, ProbeKind.Of(region, region.Steps[0]));
            var tensor = Assert.Single(Cpu.Execute(region, input, default, default).Tensors);
            var result = MemoryMarshal.Cast<byte,float>(tensor);
            var reference = MemoryMarshal.Cast<byte,float>(expected);
            Assert.Equal(reference.Length, result.Length);
            for (int i = 0; i < result.Length; ++i)
                Assert.InRange(Math.Abs(reference[i] - result[i]), 0, 3e-6f);
        }
    }

    private static OptimizerProjection AdamW(int i, float rate = .25f) =>
        new(OptimizerFamily.AdamW, i, false, rate, .125f, 0, 0, .125f, false, false, false, .5f, .75f, 0);

    [Fact]
    public void SharingNeedsIdenticalParametersAndSupportsPartialGroups()
    {
        TensorSpec x = new(ScalarType.Float32, [5]);
        TensorSpec[] shapes = [x,x,x,x,x,new(ScalarType.Float32,[])];
        RegionStep Port(int i, float rate = .25f) => new(AdamW(i, rate), [0,1,2,3,4,5]);
        var region = new Region(shapes, [Port(0),Port(1),Port(2),Port(3),Port(4)], [6,7,8,9,10], 8192);
        Assert.True(region.SharesOptimizer(4));
        var graph = ModelProto.Parser.ParseFrom(RegionModel.Compile(region, default)).Graph;
        Assert.Single(graph.Node, n => n.OpType == "Max");
        Assert.Equal(2, graph.Node.Count(n => n.OpType == "Pow"));
        var pair = new Region(shapes, [Port(0),Port(4)], [6,7], 8192);
        Assert.True(pair.SharesOptimizer(1));
        Assert.Equal(region.TensorBytes, pair.TensorBytes + 3 * x.Bytes);
        var other = new Region(shapes, [Port(0),Port(4,.5f)], [6,7], 8192);
        Assert.False(other.SharesOptimizer(1));
        Assert.True(pair.TensorBytes < other.TensorBytes);
        Assert.Throws<InvalidDataException>(() => new Region(shapes, [Port(0),Port(4)], [6,7], pair.TensorBytes - 1));
    }

    [Fact]
    public void RejectsMixedStateShapesAndInvalidCoefficients()
    {
        TensorSpec x = new(ScalarType.Float32, [5]);
        TensorSpec scalar = new(ScalarType.Float32, []);
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(AdamW(0), [x,x,scalar,x,x,scalar]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(AdamW(0), [x,x,x,x,x,x]));
        Assert.Throws<InvalidDataException>(() => AdamW(5));
        Assert.Throws<InvalidDataException>(() => AdamW(0, float.NaN));
        Assert.Throws<InvalidDataException>(() => new OptimizerProjection(OptimizerFamily.Sgd,
            1, false, .25f, .1f, 0, 0, 0, false, false, false, 0, 0, 0));
    }
}
