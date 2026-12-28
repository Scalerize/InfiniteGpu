using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Onnx;
using Xunit;
using Xunit.Abstractions;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class WeightScalingTests(ITestOutputHelper log)
{
    [Theory]
    [InlineData(false, 64, 16, 0)]
    [InlineData(false, 40, 10, 1)]
    [InlineData(false, 64, 16, 0, 1)]
    [InlineData(true, 152, 26, 0)]
    [InlineData(true, 88, 10, 1)]
    [InlineData(true, 152, 26, 0, 1)]
    public void SavedLengthsRemainOutputsWhenNormalizationIsFused(bool reverse, int bytes, int work, params int[] ports)
    {
        var schema = AtenOperations.Resolve(reverse ? "_weight_norm_interface_backward" : "_weight_norm_interface", "")!;
        TensorSpec[] inputs = reverse ? [V, V, G, G] : [V, G];
        var args = new AtenArguments(new AtenInteger("dim", 0));
        var steps = ports.Select(port => new RegionStep(
            AtenOperations.BindCall(schema, inputs, args, output: port).Operation, [.. Enumerable.Range(0, inputs.Length)])).ToArray();
        Region Build(long budget) => new(inputs, steps, [.. Enumerable.Range(inputs.Length, steps.Length)], budget);
        var program = Build(bytes);
        Assert.Equal(bytes, program.TensorBytes);
        Assert.Equal(work, RegionWork.Estimate(program));
        Assert.Throws<InvalidDataException>(() => Build(bytes - 1));
        Assert.Equal(ports.Length > 1, program.SharesNormalization(1));
        var graph = ModelProto.Parser.ParseFrom(RegionModel.Compile(program, default)).Graph;
        Assert.Single(graph.Node, n => n.OpType == (reverse ? "ReduceSum" : "ReduceL2"));
        var v = Bytes(0, 2, 4, 0);
        var g = Bytes(1, 4);
        byte[][] data = reverse ? [Bytes(1, 2, 3, 4), v, g, Bytes(2, 4)] : [v, g];
        byte[][] expected = reverse ? [Bytes(.5f, 0, 0, 4), Bytes(2, 3)] : [Bytes(0, 1, 4, 0), Bytes(2, 4)];
        var actual = new RegionRuntime([OrtRegionBackend.Cpu(1)]).Execute(program, data, default, default).Tensors;
        for (int i = 0; i < ports.Length; ++i)
            Assert.True(MemoryMarshal.Cast<byte, float>(expected[ports[i]]).SequenceEqual(MemoryMarshal.Cast<byte, float>(actual[i])));
        if (ports.Length == 1) StrictGpuOracle.VerifyIfRequested(log, program, data, [expected[ports[0]]]);
    }

    [Fact]
    public void ShapesSavedLengthsAndPublicDestinationsMustBeExplicit()
    {
        var op = AtenOperations.Resolve("_weight_norm", "")!;
        Assert.True(V.Matches(AtenOperations.BindCall(op, [V, G], new()).Result));
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(op, [V, V], new()));
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(op, [V, G], new(new AtenInteger("dim", 1))));
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(op, [V, G], new(new AtenInteger("dim", -1))));
        var backward = AtenOperations.Resolve("_weight_norm_interface_backward", "")!;
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(backward, [V, V, G, V], new(new AtenInteger("dim", 0))));
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(backward, [G, V, G, G], new(new AtenInteger("dim", 0))));
        var except = AtenOperations.Resolve("norm_except_dim", "")!;
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(except, [V], new(new AtenInteger("pow", 3))));
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(except, [V], new(new AtenInteger("dim", 2))));
    }

    private static TensorSpec V => new(ScalarType.Float32, [2, 2]);
    private static TensorSpec G => new(ScalarType.Float32, [2, 1]);
    private static byte[] Bytes(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
}
