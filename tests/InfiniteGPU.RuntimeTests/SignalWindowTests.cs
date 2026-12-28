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

public sealed class SignalWindowTests
{
    [Theory]
    [InlineData(OperationKind.HannWindow, 0, 0)]
    [InlineData(OperationKind.HammingWindow, .625f, .3125f)]
    [InlineData(OperationKind.BlackmanWindow, 0, 0)]
    [InlineData(OperationKind.BartlettWindow, 0, 0)]
    [InlineData(OperationKind.KaiserWindow, 0, 0)]
    [InlineData(OperationKind.KaiserWindow, 0, 20)]
    [InlineData(OperationKind.KaiserWindow, 0, -12)]
    public void PeriodicAndClosedEndpointsHaveExactBudgets(OperationKind kind, float alpha, float beta)
    {
        foreach (bool periodic in new[] { false, true })
        foreach (int length in new[] { 1, 2, 15, 256, 511 })
        {
            var window = new SignalWindow(kind, length, periodic, alpha, beta);
            var input = new TensorSpec(ScalarType.Float32, []);
            int bytes = checked(length * sizeof(float));
            long budget = input.Bytes + bytes + PointwiseCost.Of(window).WorkspaceBytes(bytes);
            Region Window(long limit) => new([input], [new(window, [0])], [1], limit);
            Assert.Throws<InvalidDataException>(() => Window(budget - 1));
            var region = Window(budget);
            Assert.Equal(budget, region.TensorBytes);
            using var compiled = OrtRegionBackend.Cpu(1).Compile(region, default);
            var actual = MemoryMarshal.Cast<byte, float>(Assert.Single(compiled.Run([new byte[input.Bytes]], default)));
            Assert.Equal(length, actual.Length);
            for (int i = 0; i < length; ++i)
                Assert.InRange(MathF.Abs(FactoryProbe.Reference(window, i) - actual[i]), 0, 3e-6f);
            if (length == 1) Assert.Equal(1, actual[0]);
        }
    }

    [Fact]
    public void HammingDefaultsRemainSpecificToTheSource()
    {
        var node = new NodeProto { OpType = "HammingWindow", Input = { "length" }, Output = { "values" } };
        var shape = new TensorProto { Name = "length", DataType = 7, Int64Data = { 8 } };
        var onnx = Assert.IsType<SignalWindow>(OnnxOperations.Normalize(node, 17, 0, shape));
        var schema = AtenOperations.Resolve("hamming_window", "")!;
        var aten = Assert.IsType<SignalWindow>(AtenOperations.Bind(schema, [],
            new(new AtenInteger("window_length", 8))));
        Assert.Equal(25f / 46, onnx.Alpha);
        Assert.Equal(21f / 46, onnx.Beta);
        Assert.Equal(.54f, aten.Alpha);
        Assert.Equal(.46f, aten.Beta);
        Assert.Null(OnnxOperations.Normalize(node, 17, 0));
        Assert.Null(OnnxOperations.Normalize(node, 17, 1, shape));
        node.Attribute.Add(new AttributeProto { Type = AttributeProto.Types.AttributeType.Int, Name = "periodic", I = 2 });
        Assert.Null(OnnxOperations.Normalize(node, 17, 0, shape));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SignalWindow(onnx.Kind, 0, true));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new SignalWindow(OperationKind.KaiserWindow, 16, false, beta: 21));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SignalWindow(onnx.Kind, 8, true, float.PositiveInfinity));
    }
}
