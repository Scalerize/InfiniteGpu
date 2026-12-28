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

public sealed class LayerProjectionTests(ITestOutputHelper log)
{
    [Theory]
    [InlineData(0, 1, 2)]
    [InlineData(1, 2)]
    [InlineData(0, 2)]
    [InlineData(0, 1)]
    [InlineData(1)]
    [InlineData(2)]
    public void OneNodeForEveryOrderedSubsetChargesHiddenResults(params int[] ports)
    {
        TensorSpec[] inputs = [Fp(2, 1, 2), Fp(1, 2)];
        byte[][] data = [Bytes(1, -1, 3, 5), Bytes(2, -1)];
        byte[][] expected = [Bytes(1, .5f, -1, -.5f), Bytes(0, 4), Bytes(.5f, .5f)];
        var schema = AtenOperations.Resolve("native_layer_norm", "")!;
        var args = new AtenArguments(new AtenIntegers("normalized_shape", [1, 2]), new AtenNumber("eps", 3));
        var op = new Normalization(OperationKind.LayerNormalization, -2, 3, false);
        RegionStep Step(int port)
        {
            var call = AtenOperations.BindCall(schema, inputs, args, output: port);
            Assert.Equal(op.Project(port), call.Operation);
            return new(call.Operation, [0, 1]);
        }
        Region Build(long budget) => new(inputs, [.. ports.Select(Step)],
            [.. Enumerable.Range(2, ports.Length)], budget);
        int limit = 24 + 16 + ports[^1] * 8;
        var program = Build(limit);
        Assert.Equal(limit, program.TensorBytes);
        Assert.Throws<InvalidDataException>(() => Build(limit - 1));
        Assert.Equal(32, RegionWork.Estimate(program));
        for (int i = 0; i < ports.Length; ++i)
        {
            Assert.Equal(i != 0, program.SharesNormalization(i));
            Assert.True(program.Values[2 + i].Matches(ports[i] == 0 ? inputs[0] : Fp(2, 1, 1)));
        }
        var graph = RegionModel.Compile(program, default);
        var fused = Assert.Single(ModelProto.Parser.ParseFrom(graph).Graph.Node);
        Assert.Equal("LayerNormalization", fused.OpType);
        Assert.Equal(ports[^1] + 1, fused.Output.Count);
        PortableRoundTrip.Check(program, graph);
        var result = new RegionRuntime([OrtRegionBackend.Cpu(1)]).Execute(program, data, default, default).Tensors;
        for (int i = 0; i < ports.Length; ++i) Assert.Equal(expected[ports[i]], result[i]);
        if (ports.Length == 1) StrictGpuOracle.VerifyIfRequested(log, program, data, [expected[ports[0]]]);
        if (ports.Length == 3)
        {
            Assert.Throws<NotSupportedException>(() => RegionPlanner.SplitForPorts(program, 2, default));
            Assert.Single(RegionPlanner.SplitForPorts(program, 3, default).Parts);
        }
    }

    [Fact]
    public void DistinctParametersAndInputsNeverFuseAndOnlyLayerNormalizationHasSavedStatistics()
    {
        TensorSpec[] inputs = [Fp(2, 2), Fp(2), Fp(2)];
        var op = new Normalization(OperationKind.LayerNormalization, -1, 3, false);
        foreach (bool otherSlots in new[] { false, true })
        {
            RegionStep stats = otherSlots ? new(op.Project(2), [0, 2]) :
                new(new Normalization(OperationKind.LayerNormalization, -1, .25f, false).Project(2), [0, 1]);
            var program = new Region(inputs, [new(op, [0, 1]), stats], [3, 4], 4096);
            Assert.False(program.SharesNormalization(1));
            Assert.Equal(2, ModelProto.Parser.ParseFrom(RegionModel.Compile(program, default)).Graph.Node.Count);
        }
        Assert.Throws<InvalidDataException>(() => op.Project(3));
        Assert.Throws<InvalidDataException>(() => new Normalization(OperationKind.RMSNormalization, -1, 1, false).Project(2));
        var schema = AtenOperations.Resolve("native_layer_norm", "")!;
        var args = new AtenArguments(new AtenIntegers("normalized_shape", [2]), new AtenNumber("eps", 3));
        Assert.False(Assert.IsType<Normalization>(AtenOperations.Bind(schema, [inputs[0]], args)).HasScale);
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(schema, [inputs[0], Fp(1, 2)], args));
        Assert.Throws<InvalidDataException>(() => AtenOperations.BindCall(schema, inputs, args, output: 3));
    }

    [Theory]
    [InlineData("native_layer_norm", 76, 0, 1, 2)]
    [InlineData("native_layer_norm", 76, 2)]
    [InlineData("layer_norm", 60, 0)]
    [InlineData("rms_norm", 60, 0)]
    public void NormalizationWithoutParametersGeneratesAndChargesOneUnitScale(string name, int limit, params int[] ports)
    {
        var source = Fp(2, 1, 2);
        var schema = AtenOperations.Resolve(name, "")!;
        var args = new AtenArguments(new AtenIntegers("normalized_shape", [1, 2]), new AtenNumber("eps", 3));
        RegionStep Step(int index) => new(AtenOperations.BindCall(schema, [source], args, output: index).Operation, [0]);
        Region Build(long budget) => new([source], [.. ports.Select(Step)], [.. Enumerable.Range(1, ports.Length)], budget);
        var program = Build(limit);
        Assert.Throws<InvalidDataException>(() => Build(limit - 1));
        Assert.Equal(limit, program.TensorBytes);
        Assert.Equal(34, RegionWork.Estimate(program));
        var graph = ModelProto.Parser.ParseFrom(RegionModel.Compile(program, default)).Graph;
        Assert.Single(graph.Input);
        Assert.Single(graph.Node, n => n.OpType == "ConstantOfShape");
        Assert.Single(graph.Node, n => n.OpType == (name == "rms_norm" ? "RMSNormalization" : "LayerNormalization"));
        byte[][] data = [Bytes(1, -1, -1, 1)];
        byte[][] expected = [Bytes(.5f, -.5f, -.5f, .5f), Bytes(0, 0), Bytes(.5f, .5f)];
        var values = new RegionRuntime([OrtRegionBackend.Cpu(1)]).Execute(program, data, default, default).Tensors;
        for (int i = 0; i < ports.Length; ++i) Assert.Equal(expected[ports[i]], values[i]);
        if (ports.Length == 1) StrictGpuOracle.VerifyIfRequested(log, program, data, [expected[ports[0]]]);
        Assert.Throws<InvalidDataException>(() => new Normalization(OperationKind.LayerNormalization, -1, 3,
            hasBias: true, hasScale: false));
    }

    private static TensorSpec Fp(params long[] shape) => new(ScalarType.Float32, shape);
    private static byte[] Bytes(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
}
