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

public sealed class FractionalPoolTests
{
    private static readonly RegionRuntime Cpu = new([OrtRegionBackend.Cpu(1)]);
    private static byte[] F(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void PairedSelectionSharesWindowsWithoutChangingEitherProjection(bool volume, bool indices)
    {
        var kind = ProbeKind.All().Single(k => k.Operation == OperationKind.FractionalPool &&
            k.SpatialRank == (volume ? 3 : 2) && k.Output == (indices ? ScalarType.Int64 : ScalarType.Float32));
        var probe = new CalibrationProbe(kind, 8);
        var (input, expected) = probe.Data(14);
        var result = Cpu.Execute(probe.Program, input, default, default).Tensors;
        Assert.Equal(expected, Assert.Single(result));
        var op = (FractionalPooling)probe.Program.Steps[0].Operation;
        TensorSpec[] shapes = [probe.Program.Values[0], probe.Program.Values[1]];
        FractionalPooling Pool(bool labels) => new(op.Kernel.AsSpan(), op.OutputSize.AsSpan(), labels);
        Region pair = new(shapes, [new(Pool(false), [0, 1]), new(Pool(true), [0, 1])], [2, 3], 1 << 20);
        Assert.True(pair.SharesIndexedPool(1));
        var layout = new FractionalPoolLayout(Pool(false), shapes[0], shapes[1], true);
        Assert.Equal(layout.Work, RegionWork.Estimate(pair));
        Assert.Throws<InvalidDataException>(() => new Region(shapes, pair.Steps, [2, 3], pair.TensorBytes - 1));
        var graph = ModelProto.Parser.ParseFrom(RegionModel.Compile(pair, default)).Graph;
        Assert.Equal(2, graph.Node.Count(n => n.OpType == "ArgMax"));
        Assert.Equal(expected, Cpu.Execute(pair, input, default, default).Tensors[indices ? 1 : 0]);
    }

    [Fact]
    public void SamplingOrderTiesAndOverlappingGradientsStayPerChannel()
    {
        TensorSpec[] inputs =
        [
            new(ScalarType.Float32, [2, 5, 5]), new(ScalarType.Float32, [1, 2, 2]),
            new(ScalarType.Float32, [2, 3, 3])
        ];
        FractionalPooling Pool(bool indices) => new([2, 2], [3, 3], indices);
        var backward = new IndexedPoolAdjoint(new IndexedPooling([3, 3], true));
        Region pair = new(inputs, [new(Pool(false), [0, 1]), new(Pool(true), [0, 1]),
            new(backward, [2, 0, 4])], [3, 4, 5], 1 << 20);
        float[] source = [.. Enumerable.Range(0, 25).Select(n => (float)n), .. new float[25]];
        source[25] = -0f;
        source[25 + 18] = source[25 + 19] = source[25 + 24] = float.NaN;
        byte[][] data = [F(source), F(.5f, .125f, .125f, .5f), F([.. Enumerable.Repeat(1f, 18)])];
        var result = Cpu.Execute(pair, data, default, default).Tensors;
        var positions = MemoryMarshal.Cast<byte, long>(result[1]);
        Assert.Equal(new long[] { 6, 8, 9, 11, 13, 14, 21, 23, 24 }, positions[..9].ToArray());
        Assert.Equal(0, positions[9]);
        Assert.Equal(24, positions[^1]);
        Assert.Equal(BitConverter.GetBytes(-0f), result[0][36..40]);
        Assert.True(float.IsNaN(BitConverter.ToSingle(result[0], 68)));
        var expected = new float[50];
        for (int i = 0; i < positions.Length; i++) ++expected[(i / 9) * 25 + positions[i]];
        Assert.Equal(F(expected), result[2]);
    }

    [Fact]
    public void InvalidCoordinatesAndWindowShapesFailBeforeExecution()
    {
        TensorSpec[] inputs = [new(ScalarType.Float32, [1, 5, 5]), new(ScalarType.Float32, [1, 1, 2])];
        var op = new FractionalPooling([2, 2], [3, 3], true);
        Region program = new(inputs, [new(op, [0, 1])], [2], 1 << 20);
        foreach (float bad in new[] { -.1f, 1, float.NaN, float.PositiveInfinity })
            Assert.Throws<InvalidDataException>(() => program.ValidateIndexedInputs([new byte[100], F(.25f, bad)], default));
        Assert.Throws<InvalidDataException>(() => FractionalPoolLayout.CheckSource(
            new([2, 2, 2], [2, 2, 2], true), new(ScalarType.Float32, [1, 3, 4, 4])));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(op, [inputs[0], new(ScalarType.Float32, [1, 2])]));
        var schema = AtenOperations.Resolve("fractional_max_pool2d", "")!;
        Assert.Throws<InvalidDataException>(() => AtenOperations.BindCall(schema, inputs,
            new(new AtenIntegers("kernel_size", [2, 2, 2]), new AtenIntegers("output_size", [2, 2, 2]))));
    }
}
