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

public sealed class BatchStageTests
{
    private static readonly RegionRuntime Cpu = new([OrtRegionBackend.Cpu(1)]);

    [Fact]
    public void StatisticPortsUseActualLocalAndDistributedMoments()
    {
        var cases = ProbeKind.All().Where(p => p.BatchPhase != null).ToArray();
        Assert.Equal(14, cases.Distinct().Count());
        foreach (var key in cases)
        {
            var sample = new CalibrationProbe(key, 5);
            var (input, expected) = sample.Data(17);
            var region = sample.Program;
            Assert.Equal(key, ProbeKind.Of(region, region.Steps[0]));
            var tensor = Assert.Single(Cpu.Execute(region, input, default, default).Tensors);
            var result = MemoryMarshal.Cast<byte, float>(tensor);
            var reference = MemoryMarshal.Cast<byte, float>(expected);
            Assert.Equal(reference.Length, result.Length);
            for (int i = 0; i < result.Length; ++i)
                Assert.InRange(Math.Abs(reference[i] - result[i]), 0, 3e-6f);
        }
    }

    [Fact]
    public void FourAdjacentDerivativePortsEmitTwoReductionsAndPreservePartialGroups()
    {
        TensorSpec x = new(ScalarType.Float32, [2,3,7]);
        TensorSpec vector = new(ScalarType.Float32, [3]);
        TensorSpec[] shapes = [x,x,vector,vector,vector];
        RegionStep Port(int i) => new(new BatchStage(BatchFunction.ReduceGradient, i, 0, 0), [0,1,2,3,4]);
        var region = new Region(shapes, [Port(0),Port(1),Port(2),Port(3)], [5,6,7,8], 4096);
        Assert.True(region.SharesNormalization(3));
        var graph = ModelProto.Parser.ParseFrom(RegionModel.Compile(region, default)).Graph;
        Assert.Equal(2, graph.Node.Count(n => n.OpType == "ReduceSum"));
        var pair = new Region(shapes, [Port(1),Port(3)], [5,6], 4096);
        Assert.True(pair.SharesNormalization(1));
        Assert.Equal(region.TensorBytes, pair.TensorBytes + 2 * vector.Bytes);
        Assert.Throws<InvalidDataException>(() =>
            new Region(shapes, region.Steps, [5,6,7,8], region.TensorBytes - 1));
    }

    [Fact]
    public void RunningBuffersMixedTypesAndPartialMasksAreRefused()
    {
        var schema = AtenOperations.Resolve("batch_norm_update_stats", "")!;
        TensorSpec x = new(ScalarType.Float32, [2,3,7]);
        TensorSpec vector = new(ScalarType.Float32, [3]);
        Assert.Throws<NotSupportedException>(() =>
            AtenOperations.BindCall(schema, [x,vector,vector], new(new AtenNumber("momentum", .5))));
        var backward = AtenOperations.Resolve("batch_norm_backward_reduce", "")!;
        Assert.Throws<NotSupportedException>(() => AtenOperations.BindCall(backward, [x,x,vector,vector,vector],
            new(new AtenFlag("input_g",true),new AtenFlag("weight_g",false),new AtenFlag("bias_g",true))));
        var grad = new BatchStage(BatchFunction.ApplyGradient, 0, 0, 0);
        Assert.Throws<InvalidDataException>(() =>
            RegionShapes.Infer(grad, [x,x,vector,vector,vector,vector,vector,new(ScalarType.Int64,[1])]));
    }
}
