using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;
using TensorRegion = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class FiniteDifferenceTests
{
    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public void RecoversTheDerivativeOfAQuadraticOnEachGrid(int order, bool positions)
    {
        var key = ProbeKind.All().Single(k => k.Operation == OperationKind.FiniteDifference &&
            k.NonuniformAxis == positions && k.EdgeOrder == order);
        var probe = new CalibrationProbe(key, 8);
        var (data, expected) = probe.Data(11);
        using var session = OrtRegionBackend.Cpu(1).Compile(probe.Program, default);
        var result = MemoryMarshal.Cast<byte, float>(Assert.Single(session.Run(data, default)));
        var oracle = MemoryMarshal.Cast<byte, float>(expected);
        Assert.Equal(oracle.Length, result.Length);
        for (int i = 0; i < result.Length; ++i) Assert.Equal(oracle[i], result[i], .00002f);
        var program = probe.Program;
        Assert.Throws<InvalidDataException>(() => new TensorRegion([.. program.Values.Take(program.InputCount)],
            [.. program.Steps], [program.InputCount], program.TensorBytes - 1));
    }

    [Fact]
    public void RejectsDimensionAndSpacingMismatchesEvenOnUnconsumedPorts()
    {
        var schema = AtenOperations.Resolve("gradient", "tensorarray")!;
        var matrix = new TensorSpec(ScalarType.Float32, [4, 3]);
        var x = new TensorSpec(ScalarType.Float32, [4]);
        var y = new TensorSpec(ScalarType.Float32, [3]);
        AtenBinding Bind(TensorSpec[] inputs, long[] dimensions) => AtenOperations.BindCall(schema, inputs,
            new(new AtenIntegers("dim", dimensions)), output: 0, listLength: 2);
        Assert.Equal([0, 1], Bind([matrix, x, y], [0, -1]).Operands);
        Assert.Throws<InvalidDataException>(() => Bind([matrix, x], [0, 1]));
        Assert.Throws<InvalidDataException>(() => Bind([matrix, x, y], [0, -2]));
        Assert.Throws<InvalidDataException>(() => Bind([matrix, x, x], [0, 1]));
        Assert.Throws<InvalidDataException>(() => Bind([matrix, y, x], [0, 1]));
        Assert.Throws<InvalidDataException>(() => Bind([matrix, x, y], [0, -3]));
        Assert.Throws<InvalidDataException>(() => new FiniteDifference(0, 1, 0));
        Assert.Throws<InvalidDataException>(() => new FiniteDifference(0, 2).Length([2]));
        Assert.Throws<InvalidDataException>(() => new FiniteDifference(0).Length([65537]));
    }
}
