using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class DynamicQuantizationTests
{
    private static byte[] Bytes(float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();

    [Theory]
    [InlineData(0, 0, 0, 0)]
    [InlineData(0, 0.5f, 1.5f, 255)]
    [InlineData(0, -0.5f, -1.5f, -255)]
    [InlineData(-2, -1, 0, 3)]
    [InlineData(1, 1, 1, 1)]
    public void OneEvaluationProducesValuesScaleAndOffset(float a, float b, float c, float d)
    {
        float[] x = [a, b, c, d];
        var program = Build();
        float min = Math.Min(0, x.Min()), max = Math.Max(0, x.Max());
        float scale = min == max ? 1f : (max - min) / 255f;
        byte zero = (byte)Math.Clamp(MathF.Round(-min / scale), 0, 255);
        byte[] expected = x.Select(v => (byte)Math.Clamp(MathF.Round(v / scale) + zero, 0, 255)).ToArray();
        byte[][] data = [Bytes(x)];
        var emitted = RegionModel.Build(program, default);
        var node = Assert.Single(emitted.Graph.Node, n => n.OpType == "DynamicQuantizeLinear");
        Assert.Equal(3, node.Output.Count);
        Assert.True(program.SharesQuantization(1));
        Assert.True(program.SharesQuantization(2));
        Assert.False(program.SharesQuantization(3));
        var result = new RegionRuntime([OrtRegionBackend.Cpu(1)]).Execute(program, data, default, default);
        Assert.Equal(expected, result.Tensors[0]);
        Assert.Equal(Bytes([scale]), result.Tensors[1]);
        Assert.Equal(new[] { zero }, result.Tensors[2]);
        Assert.Equal(Bytes(expected.Select(v => (v - zero) * scale).ToArray()), result.Tensors[3]);
        Assert.Throws<InvalidDataException>(() => Build(program.TensorBytes - 1));
    }

    [Fact]
    public void FiniteRepresentableRangesAreRecheckedForEveryCall()
    {
        var program = Build();
        foreach (float bad in new float[] { float.NaN, float.NegativeInfinity, float.PositiveInfinity })
            Assert.Throws<InvalidDataException>(() => program.ValidateIndexedInputs([Bytes([1, 2, 3, bad])], default));
        Assert.Throws<NotSupportedException>(() =>
            program.ValidateIndexedInputs([Bytes([0, 0, 0, float.Epsilon])], default));
        Assert.Throws<NotSupportedException>(() =>
            program.ValidateIndexedInputs([Bytes([float.MinValue, 0, 1, float.MaxValue])], default));
        program.ValidateIndexedInputs([Bytes([0, 1, 2, 3])], default);
        Assert.Throws<InvalidDataException>(() => new Region([new(ScalarType.Int64, [2])],
            [new(new DynamicQuantization(), [0])], [1], 1024));
    }

    [Fact]
    public void CalibrationIndependentlyChecksEachPort()
    {
        foreach (var port in Enum.GetValues<QuantizedPort>())
        {
            var kind = new ProbeKind(OperationKind.DynamicQuantizeLinear, ScalarType.Float32) { QuantizedOutput = port };
            var probe = new CalibrationProbe(kind, 8);
            Assert.Equal(kind, ProbeKind.Of(probe.Program, probe.Program.Steps[0]));
            var (data, expected) = probe.Data(33);
            var result = new RegionRuntime([OrtRegionBackend.Cpu(1)]).Execute(probe.Program, data, default, default);
            Assert.Equal(expected, Assert.Single(result.Tensors));
        }
    }

    private static Region Build(long budget = 1 << 20) =>
        new([new(ScalarType.Float32, [2, 2])],
            [new(new DynamicQuantization(), [0]),
             new(new DynamicQuantization(QuantizedPort.Scale), [0]),
             new(new DynamicQuantization(QuantizedPort.ZeroPoint), [0]),
             new(new LinearQuantization(false, true), [1, 2, 3])],
            [1, 2, 3, 4], budget);
}
