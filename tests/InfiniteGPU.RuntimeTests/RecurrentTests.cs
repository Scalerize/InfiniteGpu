using System.Runtime.InteropServices;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using AttributeKind = Onnx.AttributeProto.Types.AttributeType;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class RecurrentTests
{
    [Theory]
    [InlineData(7)]
    [InlineData(14)]
    [InlineData(22)]
    public void RecurrentKernelsMatchTheirOriginalRevisionAndIndependentSteps(int revision)
    {
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        var runtime = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        int count = 0;
        foreach (var kind in new[] { OperationKind.RNN, OperationKind.GRU, OperationKind.LSTM })
        foreach (var recurrence in RecurrentProbe.Cases(kind))
        {
            if (recurrence.Layout != RecurrentLayout.Grouped) continue;
            var key = new ProbeKind(kind, ScalarType.Float32) { Recurrence = recurrence };
            var probe = new CalibrationProbe(key, 5);
            var program = probe.Program;
            var (data, expected) = probe.Data(3);
            var source = ModelProto.Parser.ParseFrom(RegionModel.Compile(program, default));
            var node = source.Graph.Node.Single(n => n.OpType == kind.ToString());
            source.Graph.Node.Clear();
            source.Graph.Node.Add(node);
            node.Output.Clear();
            node.Output.Add(source.Graph.Output[0].Name);
            source.OpsetImport[0].Version = revision;
            var op = Assert.IsType<RecurrentLayer>(OnnxOperations.Normalize(node, revision, 3));
            Assert.Equal(program.Steps[0].Operation, op);
            Assert.Equal(key, ProbeKind.Of(program, program.Steps[0]));
            Assert.True(RegionWork.Estimate(program) > expected.Length);
            Compare(expected, OnnxRevisionTests.RunOriginal(source, program, data, options));
            Compare(expected, Assert.Single(runtime.Execute(program, data, default, default).Tensors));
            ++count;
        }
        Assert.Equal(18, count);
    }

    [Fact]
    public void EveryStackedCellAndPackedProbeVerifiesGateOrder()
    {
        var runtime = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        foreach (var key in ProbeKind.All().Where(k => RecurrentLayer.Supports(k.Operation)))
        {
            var probe = new CalibrationProbe(key, 7);
            Assert.Equal(key, ProbeKind.Of(probe.Program, probe.Program.Steps[0]));
            var (data, expected) = probe.Data(1);
            Compare(expected, Assert.Single(runtime.Execute(probe.Program, data, default, default).Tensors));
        }
    }

    [Fact]
    public void SeparateHiddenAndCellProjectionsRunOnceEvenWithMissingOptionalBias()
    {
        var node = new NodeProto
        {
            OpType = "LSTM", Input = { "x", "w", "r", "", "lengths", "h", "c", "peepholes" },
            Output = { "", "hn", "cn" }, Attribute = { Attribute("hidden_size", 1), Attribute("layout", 1) }
        };
        var op = Assert.IsType<RecurrentLayer>(OnnxOperations.Normalize(node, 14, 3));
        Assert.Equal(new RecurrentPorts(false, true, true, true, true), op.Ports);
        Assert.Equal(RecurrentOutput.Hidden, op.Output);
        var x = new TensorSpec(ScalarType.Float32, [2, 2, 1]);
        var weights = new TensorSpec(ScalarType.Float32, [1, 4, 1]);
        var state = new TensorSpec(ScalarType.Float32, [2, 1, 1]);
        TensorSpec[] inputs = [x, weights, weights, new(ScalarType.Int32, [2]), state, state, new(ScalarType.Float32, [1, 3])];
        RegionStep first = new(op, [0, 1, 2, 3, 4, 5, 6]);
        RegionStep last = new(op.Select(RecurrentOutput.Cell), first.Inputs);
        var pair = new Region(inputs, [first, last], [7, 8], 4096);
        Assert.True(pair.SharesRecurrent(1));
        var single = new Region(inputs, [first], [7], 4096);
        Assert.Equal(single.TensorBytes + state.Bytes, pair.TensorBytes);
        Assert.Equal(RegionWork.Estimate(single), RegionWork.Estimate(pair));
        Assert.Equal(1, Kernels(pair));
        var separate = new Region(inputs, [first, last with { Inputs = [0, 2, 1, 3, 4, 5, 6] }], [7, 8], 4096);
        Assert.Equal(2, Kernels(separate));
        Assert.Equal(2 * RegionWork.Estimate(single), RegionWork.Estimate(separate));
        Assert.Throws<InvalidDataException>(() => new Region(inputs, [first, last], [7, 8], pair.TensorBytes - 1));

        byte[][] data = [Floats(0, 0, 0, 0), new byte[16], new byte[16], Ints(2, 1),
            Floats(0, 0), Floats(1, -1), new byte[12]];
        var runtime = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        var result = runtime.Execute(pair, data, default, default);
        Compare(Floats(.5f * MathF.Tanh(.25f), -.5f * MathF.Tanh(.5f)), result.Tensors[0]);
        Compare(Floats(.25f, -.5f), result.Tensors[1]);
        foreach (var malformed in new[] { Ints(-1, 1), Ints(2, 3), Ints(2) })
        {
            data[3] = malformed;
            Assert.Throws<InvalidDataException>(() => pair.ValidateIndexedInputs(data, default));
        }

        static int Kernels(Region r) => ModelProto.Parser.ParseFrom(RegionModel.Compile(r, default))
            .Graph.Node.Count(n => n.OpType == "LSTM");
    }

    [Fact]
    public void PackedBatchSizesAreBoundedAndValidatedBeforeUse()
    {
        var op = new RecurrentLayer(OperationKind.RNN, 1, new(false, true, true, false, false),
            layout: RecurrentLayout.Packed, relu: true);
        TensorSpec[] inputs = [new(ScalarType.Float32, [6, 1]), new(ScalarType.Int64, [3]),
            new(ScalarType.Float32, [1, 3, 1]), new(ScalarType.Float32, [1, 1])];
        RegionStep step = new(op, [0, 1, 2, 3, 3]);
        var program = new Region(inputs, [step, new(op.Select(RecurrentOutput.Hidden), step.Inputs)], [4, 5], 32768);
        byte[][] data = [Floats(1, 2, 3, 4, 5, 6), Longs(3, 2, 1), Floats(0, 0, 0), Floats(1)];
        var actual = new RegionRuntime([OrtRegionBackend.Cpu(1)]).Execute(program, data, default, default);
        Compare(Floats(1, 2, 3, 5, 7, 11), actual.Tensors[0]);
        Compare(Floats(11, 7, 3), actual.Tensors[1]);

        foreach (var invalid in new[] { Longs(2, 2, 2), Longs(3, 1, 2), Longs(3, 1, 1), Longs(3, 3, 0),
            Longs(3, 2, -1), Longs(3, long.MaxValue, 1), Longs(3) })
        {
            data[1] = invalid;
            Assert.Throws<InvalidDataException>(() => program.ValidateIndexedInputs(data, default));
        }
        Assert.Throws<NotSupportedException>(() => new Region(inputs,
            [new(new TensorOperation(OperationKind.Identity), [1]), step with { Inputs = [0, 4, 2, 3, 3] }], [5], 32768));
    }

    [Fact]
    public void InvalidShapesAndUnrepresentedAttributesStayOutOfTheSharedPath()
    {
        var node = new NodeProto
        {
            OpType = "GRU", Input = { "x", "w", "r" }, Output = { "y" },
            Attribute = { Attribute("hidden_size", 4), Attribute("layout", 1) }
        };
        Assert.Null(OnnxOperations.Normalize(node, 7, 3));
        var op = Assert.IsType<RecurrentLayer>(OnnxOperations.Normalize(node, 22, 3));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(op,
            [new(ScalarType.Float32, [1, 4, 2]), new(ScalarType.Float32, [1, 12, 3]), new(ScalarType.Float32, [1, 12, 4])]));
        node.Attribute.Add(Attribute("input_forget", 0));
        Assert.Null(OnnxOperations.Normalize(node, 22, 3));
        node.Attribute[2] = new AttributeProto { Name = "activations", Type = AttributeKind.Strings,
            Strings = { ByteString.CopyFromUtf8("Relu"), ByteString.CopyFromUtf8("Tanh") } };
        Assert.Null(OnnxOperations.Normalize(node, 22, 3));
        node.Attribute.RemoveAt(2);
        node.Output.Add("y");
        Assert.Null(OnnxOperations.Normalize(node, 22, 3));
        var schema = AtenOperations.Resolve("lstm", "input")!;
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(schema,
            [new(ScalarType.Float32, [1, 4, 2]), new(ScalarType.Float32, [2, 4, 1])],
            new(new AtenFlag("has_biases", false), new AtenInteger("num_layers", 2),
                new AtenNumber("dropout", .5), new AtenFlag("train", true),
                new AtenFlag("bidirectional", false), new AtenFlag("batch_first", false))));
    }

    private static AttributeProto Attribute(string key, long value) => new() { Name = key, Type = AttributeKind.Int, I = value };
    private static byte[] Floats(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    private static byte[] Ints(params int[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    private static byte[] Longs(params long[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    private static void Compare(byte[] expected, byte[] result)
    {
        Assert.Equal(expected.Length, result.Length);
        var reference = MemoryMarshal.Cast<byte, float>(expected);
        var actual = MemoryMarshal.Cast<byte, float>(result);
        for (int i = 0; i < reference.Length; i++)
            Assert.True(Math.Abs(reference[i] - actual[i]) < 2e-5f,
                $"Element {i}, expected {reference[i]:R}, received {actual[i]:R}.");
    }
}
