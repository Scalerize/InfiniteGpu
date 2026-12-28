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

public sealed class ActivationGradientTests
{
    private static readonly TensorSpec Value = new(ScalarType.Float32, [2, 5]);

    [Fact]
    public void EveryBackwardCompositionAccountsForItsEntireUnfusedGraph()
    {
        foreach (var kind in Enum.GetValues<OperationKind>().Where(op =>
                     op is >= OperationKind.ThresholdGradient and <= OperationKind.TanhGeluGradient))
        {
            var step = new RegionStep(new ActivationGradient(kind), [0, 1]);
            var region = new Region([Value, Value], [step], [2], 4096);
            var graph = ModelProto.Parser.ParseFrom(RegionModel.Compile(region, default)).Graph;
            int masks = graph.Node.Count(n => n.OpType is "Greater" or "GreaterOrEqual" or "Less" or
                "LessOrEqual" or "And" or "Or");
            long bytes = (2 + graph.Node.Count - masks) * Value.Bytes + 10 * masks + 4 * graph.Initializer.Count;
            Assert.Equal(bytes, region.TensorBytes);
            Assert.Equal(10L * graph.Node.Count, RegionWork.Estimate(region));
            Assert.Throws<InvalidDataException>(() => new Region([Value, Value], [step], [2], bytes - 1));
            _ = new Region([Value, Value], [step], [2], bytes);
        }
    }

    [Fact]
    public void ThresholdMasksInfiniteCotangentsWithoutMultiplyingByZero()
    {
        float[] cotangent = [float.PositiveInfinity, float.NegativeInfinity, 4, -5, 6, 7, 8, 9, 10, 11];
        float[] input = [-1, 0, -.25f, 1e-5f, 1, 2, 3, 4, 5, 6];
        var step = new RegionStep(new ActivationGradient(OperationKind.ThresholdGradient), [0, 1]);
        var region = new Region([Value, Value], [step], [2], 4096);
        var cpu = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        var result = cpu.Execute(region, [Bytes(cotangent), Bytes(input)], default, default).Tensors[0];
        Assert.Equal(Bytes([0, 0, 0, -5, 6, 7, 8, 9, 10, 11]), result);

        static byte[] Bytes(float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    }

    [Fact]
    public void RejectsMismatchedPortsInvalidParametersAndAmbiguousSavedResults()
    {
        var op = new ActivationGradient(OperationKind.SigmoidGradient);
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(op, [Value]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(op, [Value, new(ScalarType.Float32, [5])]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(op, [Value, new(ScalarType.Int64, [2, 5])]));
        Assert.Throws<InvalidDataException>(() => new ActivationGradient(OperationKind.SigmoidGradient, 1));
        Assert.Throws<InvalidDataException>(() => new ActivationGradient(OperationKind.HardTanhGradient, 2, -2));
        Assert.Throws<InvalidDataException>(() => new ActivationGradient(OperationKind.SoftplusGradient, 0));
        Assert.Throws<InvalidDataException>(() => new ActivationGradient(OperationKind.ThresholdGradient, float.NaN));
        var schema = AtenOperations.Resolve("leaky_relu_backward", "")!;
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(schema, [Value, Value],
            new(new AtenNumber("negative_slope", -.2), new AtenFlag("self_is_result", true))));
    }
}
