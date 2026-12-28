using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class MomentProjectionTests
{
    private static readonly RegionRuntime Cpu = new([OrtRegionBackend.Cpu(1)]);
    private static TensorSpec F(params long[] shape) => new(ScalarType.Float32, shape);
    private static byte[] Raw(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();

    [Fact]
    public void FunctionalUpdatesReturnNewBuffersAndUseUnbiasedVarianceForEveryProjectionSubset()
    {
        TensorSpec[] inputs = [F(2,2,2), F(2), F(2), F(2), F(2)];
        byte[][] data = [Raw(-1,1,1,3,-1,1,1,3), Raw(2,-4), Raw(1,-1), Raw(8,-6), Raw(4,8)];
        byte[][] reference = [Raw(0,2,1,-3,0,2,1,-3), Raw(0,2), Raw(.5f,.5f), Raw(2,0), Raw(2,3)];
        for (int mask = 1; mask < 32; ++mask)
        {
            int[] ports = [.. Enumerable.Range(0,5).Where(i => (mask & 1 << i) != 0)];
            Region Build(long limit) => new(inputs, [.. ports.Select(p => new RegionStep(
                new BatchStatistics(false, p, 3, .75f), [0,1,2,3,4]))],
                [.. Enumerable.Range(5,ports.Length)], limit);
            var region = Build(4096);
            Assert.Throws<InvalidDataException>(() => Build(region.TensorBytes - 1));
            var graph = ModelProto.Parser.ParseFrom(RegionModel.Compile(region, default)).Graph;
            Assert.Equal((mask & (1 | 4 | 16)) == 0 ? 1 : 2, graph.Node.Count(n => n.OpType == "ReduceMean"));
            var actual = Cpu.Execute(region, data, default, default).Tensors;
            for (int i = 0; i < ports.Length; ++i) Assert.Equal(reference[ports[i]], actual[i]);
            Assert.Equal(Raw(8,-6), data[3]);
            Assert.Equal(Raw(4,8), data[4]);
        }
        Assert.Throws<InvalidDataException>(() => new BatchStatistics(true, 1, 3, .75f));
        Assert.Throws<InvalidDataException>(() => new BatchStatistics(false, 4, 3));
        Assert.Throws<InvalidDataException>(() => new BatchStatistics(false, 1, 3, float.NaN));
        var call = AtenOperations.Resolve("_native_batch_norm_legit_functional", "")!;
        Assert.Throws<NotSupportedException>(() => AtenOperations.BindCall(call, inputs,
            new(new AtenFlag("training", false), new AtenNumber("eps", 3), new AtenNumber("momentum", .5f))));
    }

    [Fact]
    public void RmsRetainsOneInverseAndReducesScaleAcrossLeadingAxes()
    {
        var shape = F(2,1,2);
        var weight = F(1,2);
        var inverse = F(2,1,1);
        byte[] source = Raw(1,-1,1,-1), scale = Raw(2,4), grad = Raw(1,2,-1,3);
        var op = new Normalization(OperationKind.RMSNormalization, -2, 3, false);
        Region Build(long limit) => new([shape, weight, shape],
            [new(op,[0,1]), new(op.Project(1),[0,1]),
             new(new LayerNormAdjoint(2, 0, true),[2,0,4,1]), new(new LayerNormAdjoint(2, 1, true),[2,0,4,1])],
            [3,4,5,6],limit);
        var region = Build(4096);
        Assert.Throws<InvalidDataException>(() => Build(region.TensorBytes - 1));
        var graph = ModelProto.Parser.ParseFrom(RegionModel.Compile(region, default)).Graph;
        Assert.Single(graph.Node, x => x.OpType == "Reciprocal");
        Assert.True(inverse.Matches(region.Values[4]));
        var values = Cpu.Execute(region, [source,scale,grad], default, default).Tensors;
        Assert.Equal(Raw(1,-2,1,-2), values[0]);
        Assert.Equal(Raw(.5f,.5f), values[1]);
        Assert.Equal(Raw(1.375f,3.625f,-.125f,5.125f), values[2]);
        Assert.Equal(Raw(0,-2.5f), values[3]);
        var adjoint = new LayerNormAdjoint(2, 0, true);
        Assert.Throws<InvalidDataException>(() => new LayerNormAdjoint(2, 2, true));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(adjoint, [shape,shape,F(2),weight]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(adjoint, [shape,shape,inverse,F(2)]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(adjoint, [shape,shape,inverse,weight,weight]));
    }

    [Fact]
    public void OnlyNewProbeProfilesPredictTheCorrespondingForwardAndBackwardValues()
    {
        var probes = ProbeKind.All().Where(p => p.BatchUpdates || p.Operation == OperationKind.RMSNormalizationGradient ||
            p.Operation == OperationKind.RMSNormalization && p.NormalizationPort == 1).ToArray();
        Assert.Equal(9, probes.Length);
        foreach (var key in probes)
        {
            var sample = new CalibrationProbe(key, 5);
            var (input, expected) = sample.Data(3);
            var program = sample.Program;
            Assert.Equal(key, ProbeKind.Of(program, program.Steps[0]));
            var values = Assert.Single(Cpu.Execute(program, input, default, default).Tensors);
            var result = MemoryMarshal.Cast<byte,float>(values);
            var reference = MemoryMarshal.Cast<byte,float>(expected);
            Assert.Equal(reference.Length, result.Length);
            for (int i = 0; i < result.Length; ++i)
                Assert.InRange(Math.Abs(result[i] - reference[i]), 0, 1e-5f);
        }
    }
}
