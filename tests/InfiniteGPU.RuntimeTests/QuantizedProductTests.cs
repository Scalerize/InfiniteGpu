using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using TensorRegion = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class QuantizedProductTests
{
    private static readonly TensorSpec Scale = new(ScalarType.Float32, []);
    private static readonly TensorSpec Zero = new(ScalarType.UInt8, []);
    private static readonly TensorSpec Bias = new(ScalarType.Int32, [1]);
    private static readonly TensorSpec Filter = new(ScalarType.UInt8, [1, 1, 1, 1]);

    [Fact]
    public void EveryRevisionAndEveryZeroPointCombinationMatchesNativeAndIntegerReference()
    {
        int revisions = 0, paths = 0;
        var cpu = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        foreach (var schema in LibrarySchemas.Standard.EnumerateSignatures())
        {
            if (OnnxOperations.Kind(schema) is not { } kind || !QuantizedCase.Supports(kind)) continue;
            revisions++;
            foreach (var combination in QuantizedCase.Cases(kind))
            {
                var key = new ProbeKind(kind, ScalarType.UInt8) { Product = combination };
                var probe = new CalibrationProbe(key, 9);
                var (inputs, expected) = probe.Data(11);
                var original = probe.Program;
                var raw = ModelProto.Parser.ParseFrom(RegionModel.Compile(original, default));
                var opset = schema.Since!.Value;
                raw.OpsetImport.Single().Version = opset;
                var node = Assert.Single(raw.Graph.Node);
                schema.CheckCall(node.Input, node.Output, node.Attribute.Select(a => a.Name));
                if (!combination.LeftZero && combination.RightZero) Assert.Empty(node.Input[2]);
                var op = Assert.IsType<QuantizedProduct>(
                    OnnxOperations.Normalize(node, opset, original.Values[0].Dimensions.Length));
                Assert.Equal(combination.LeftZero, op.LeftZero);
                Assert.Equal(combination.RightZero, op.RightZero);
                Assert.Equal(combination.Bias, op.Window?.HasBias == true);
                var graph = new TensorRegion(original.Values.Take(original.InputCount).ToArray(),
                    [new(op, original.Steps[0].Inputs)], [original.InputCount], 1 << 20);
                Assert.Equal(key, ProbeKind.Of(graph, graph.Steps[0]));
                Assert.Equal(81 * (8L + (combination.Bias ? 1 : 0) + (op.Rescale ? 3 : 0)), RegionWork.Estimate(graph));
                Assert.Equal(expected, OnnxRevisionTests.RunOriginal(raw, original, inputs, options));
                Assert.Equal(expected, Assert.Single(cpu.Execute(graph, inputs, default, default).Tensors));
                paths++;
            }
        }
        Assert.Equal(5, revisions);
        Assert.Equal(12, paths);
    }

    [Fact]
    public void BatchedIntegerProductKeepsSignedAccumulatorsUntilExplicitCast()
    {
        var op = new QuantizedProduct(OperationKind.MatMulInteger, leftZero: false, rightZero: true);
        var graph = new TensorRegion([new(ScalarType.UInt8, [2, 1, 3]), new(ScalarType.UInt8, [3, 2]), Zero],
            [new(op, [0, 1, 2]), new(new TensorConversion(ScalarType.Float32), [3])], [3, 4], 1024);
        byte[][] data = [[1, 2, 3, 2, 0, 1], [1, 4, 2, 7, 3, 1], [3]];
        var actual = new RegionRuntime([OrtRegionBackend.Cpu(1)]).Execute(graph, data, default, default);
        Assert.Equal(new long[] { 2, 1, 2 }, graph.Values[3].Dimensions.ToArray());
        Assert.Equal(new[] { -4, 3, -4, 0 }, MemoryMarshal.Cast<byte, int>(actual.Tensors[0]).ToArray());
        Assert.Equal(new[] { -4f, 3, -4, 0 }, MemoryMarshal.Cast<byte, float>(actual.Tensors[1]).ToArray());
    }

    [Fact]
    public void GroupedConvolutionUsesTheSameWindowAndASignedBiasForEachChannel()
    {
        var op = new QuantizedProduct(OperationKind.QLinearConv, new Convolution(2, 2, true, [], [], []));
        var graph = new TensorRegion([new(ScalarType.UInt8, [1, 2, 1, 4]), Scale, Zero,
            new(ScalarType.UInt8, [2, 1, 1, 1]), Scale, Zero, Scale, Zero, new(ScalarType.Int32, [2])],
            [new(op, [0, 1, 2, 3, 4, 5, 6, 7, 8])], [9], 1024);
        byte[][] data = [[0, 1, 2, 255, 0, 1, 2, 255], BitConverter.GetBytes(.5f), [1],
            [11, 6], BitConverter.GetBytes(1f), [8], BitConverter.GetBytes(1f), [127],
            MemoryMarshal.AsBytes(new int[] { 2, -1 }.AsSpan()).ToArray()];
        var actual = new RegionRuntime([OrtRegionBackend.Cpu(1)]).Execute(graph, data, default, default);
        // Halfway values round to even before adding the output zero point.
        Assert.Equal(new byte[] { 127, 128, 129, 255, 127, 127, 125, 0 }, Assert.Single(actual.Tensors));
    }

    [Fact]
    public void InvalidScalesAndBiasOverflowFailBeforeTheNativeBackend()
    {
        var op = new QuantizedProduct(OperationKind.QLinearConv, new Convolution(2, 1, true, [], [], []));
        TensorSpec[] ports = [Filter, Scale, Zero, Filter, Scale, Zero, Scale, Zero, Bias];
        RegionStep step = new(op, [0, 1, 2, 3, 4, 5, 6, 7, 8]);
        var graph = new TensorRegion(ports, [step], [9], 1024);
        var one = BitConverter.GetBytes(1f);
        byte[][] data = [[255], one, [0], [255], one, [0], one, [0], BitConverter.GetBytes(1)];
        graph.ValidateIndexedInputs(data, default);
        foreach (int i in new[] { 1, 4, 6 })
        {
            foreach (float invalid in new[] { 0, -1, float.NaN, float.PositiveInfinity, float.Epsilon })
            {
                data[i] = BitConverter.GetBytes(invalid);
                Assert.Throws<InvalidDataException>(() => graph.ValidateIndexedInputs(data, default));
            }
            data[i] = one;
        }
        data[8] = BitConverter.GetBytes(int.MaxValue);
        Assert.Throws<NotSupportedException>(() => graph.ValidateIndexedInputs(data, default));
        data[8] = BitConverter.GetBytes(int.MinValue);
        Assert.Throws<NotSupportedException>(() => graph.ValidateIndexedInputs(data, default));
        data[8] = [0];
        Assert.Throws<InvalidDataException>(() => graph.ValidateIndexedInputs(data, default));
        ports[8] = new(ScalarType.Int32, [2]);
        Assert.Throws<InvalidDataException>(() => new TensorRegion(ports, [step], [9], 1024));
    }

    [Fact]
    public void UnrepresentableInputsAndPlansAreDeclinedBeforeExecution()
    {
        var op = new QuantizedProduct(OperationKind.MatMulInteger, leftZero: false, rightZero: false);
        var step = new RegionStep(op, [0, 1]);
        Assert.Throws<NotSupportedException>(() => new TensorRegion(
            [new(ScalarType.UInt8, [1, 33026]), new(ScalarType.UInt8, [33026, 1])], [step], [2], 1 << 20));
        Assert.Throws<NotSupportedException>(() => new TensorRegion(
            [new(ScalarType.UInt8, [4]), new(ScalarType.UInt8, [4, 2])], [step], [2], 1024));
        Assert.Throws<InvalidDataException>(() => new TensorRegion(
            [new(ScalarType.UInt8, [1, 4]), new(ScalarType.UInt8, [4, 2])], [step], [2], 20));
        var node = new NodeProto { OpType = "QLinearMatMul", Input = { "a", "s", "", "b", "s", "z", "s", "z" },
            Output = { "y" } };
        Assert.Null(OnnxOperations.Normalize(node, 21, 2));
        node.Input[2] = "z";
        Assert.Null(OnnxOperations.Normalize(node, 9, 2));
        Assert.IsType<QuantizedProduct>(OnnxOperations.Normalize(node, 21, 2));
    }
}
