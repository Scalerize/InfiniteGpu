using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using InfiniteGPU.Runtime.OnnxRuntime;
using Onnx;
using Xunit;
using Xunit.Abstractions;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class LayerGradientTests(ITestOutputHelper log)
{
    [Theory]
    [InlineData(0, 1, 2)]
    [InlineData(0, 1)]
    [InlineData(0, 2)]
    [InlineData(1, 2)]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void SavedStatisticsDriveOrderedGradientsWithoutUnrequestedOutputs(params int[] ports)
    {
        TensorSpec[] inputs = [Fp(2, 2), Fp(2, 2), Fp(2, 1), Fp(2, 1), Fp(2), Fp(2)];
        byte[][] data = [Bytes(1, 2, 2, -2), Bytes(3, 1, 1, 3), Bytes(2, 2), Bytes(.5f, 1), Bytes(2, -1), Bytes(0, 0)];
        byte[][] expected = [Bytes(.75f, -.75f, 0, 0), Bytes(-1.5f, -3), Bytes(3, 0)];
        var schema = AtenOperations.Resolve("native_layer_norm_backward", "")!;
        var args = new AtenArguments(new AtenIntegers("normalized_shape", [2]), new AtenIntegers("output_mask", [1, 1, 1]));
        RegionStep Step(int port)
        {
            var call = AtenOperations.BindCall(schema, inputs, args, output: port);
            Assert.Equal(new LayerNormAdjoint(1, port), call.Operation);
            return new(call.Operation, [0, 1, 2, 3, 4, 5]);
        }
        Region Build(long budget) => new(inputs, [.. ports.Select(Step)],
            [.. Enumerable.Range(6, ports.Length)], budget);
        int limit = 64 + (ports.Contains(0) ? 152 : ports.Contains(1) ? 32 : 0)
            + (ports.Contains(1) ? 32 : 0) + (ports.Contains(2) ? 16 : 0);
        var program = Build(limit);
        Assert.Equal(limit, program.TensorBytes);
        Assert.Throws<InvalidDataException>(() => Build(limit - 1));
        var graph = RegionModel.Compile(program, default);
        var model = ModelProto.Parser.ParseFrom(graph).Graph;
        Assert.Equal(ports.Contains(0) ? 2 : 0, model.Node.Count(n => n.OpType == "ReduceMean"));
        Assert.Equal(ports.Count(p => p > 0), model.Node.Count(n => n.OpType == "ReduceSum"));
        PortableRoundTrip.Check(program, graph);
        var result = new RegionRuntime([OrtRegionBackend.Cpu(1)]).Execute(program, data, default, default).Tensors;
        for (int i = 0; i < ports.Length; ++i)
        {
            Assert.True(program.Values[6 + i].Matches(ports[i] == 0 ? inputs[0] : inputs[4]));
            Assert.Equal(ports[i] == 0 ? 40 : ports[i] == 1 ? i == 0 ? 16 : 8 : 4, RegionWork.EstimateStep(program, i));
            var actual = MemoryMarshal.Cast<byte, float>(result[i].AsSpan());
            Assert.True(MemoryMarshal.Cast<byte, float>(expected[ports[i]]).SequenceEqual(actual));
        }
        if (ports.Length == 1) StrictGpuOracle.VerifyIfRequested(log, program, data, [expected[ports[0]]]);
    }

    [Fact]
    public void RejectsMismatchedParametersAndStatisticsAndMasksWithMissingTensorResults()
    {
        TensorSpec[] inputs = [Fp(2, 2), Fp(2, 2), Fp(2, 1), Fp(2, 1), Fp(2), Fp(2)];
        var schema = AtenOperations.Resolve("native_layer_norm_backward", "")!;
        var shape = new AtenIntegers("normalized_shape", [2]);
        AtenArguments Args(params long[] flags) => new(shape, new AtenIntegers("output_mask", flags));
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(schema, inputs, Args(1, 1, 0)));
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(schema, inputs[..5], Args(1, 1, 1)));
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(schema, inputs, Args(1, 1)));
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(schema, inputs, Args(1, 2, 1)));
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(schema,
            [inputs[0], inputs[1], Fp(2), Fp(2), inputs[4], inputs[5]], Args(1, 1, 1)));
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(schema,
            [.. inputs[..5], Fp(1, 2)], Args(1, 1, 1)));
    }

    private static TensorSpec Fp(params long[] shape) => new(ScalarType.Float32, shape);
    private static byte[] Bytes(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
}
