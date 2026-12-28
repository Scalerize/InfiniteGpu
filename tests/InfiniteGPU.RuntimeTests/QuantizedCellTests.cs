using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class QuantizedCellTests
{
    private static FxTensor F(int[] dimensions, params float[] values) =>
        new(FxElementType.Float32, dimensions, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
    private static FxTensor[] Inputs() =>
    [
        F([1, 2], 0, 255), F([1, 2], 255, 0),
        new(FxElementType.Int8, [2, 2], [1, 2, 3, 4]),
        new(FxElementType.Int8, [2, 2], [5, 6, 7, 8]),
        F([2], 1, -3), F([2], -2, 1),
        new(FxElementType.Int32, [2], MemoryMarshal.AsBytes((ReadOnlySpan<int>)[1, 5]).ToArray()),
        new(FxElementType.Int32, [2], MemoryMarshal.AsBytes((ReadOnlySpan<int>)[15, 19]).ToArray())
    ];

    private static FxStep Pack(int slot) => new(FxOp.Aten, slot,
        Call: new("fbgemm_pack_quantized_matrix", "", [slot], new()));
    private static FxAtenCall Cell => new("quantized_rnn_relu_cell", "", [0, 1, 2, 3, 4, 5, 8, 9, 6, 7],
        new(new AtenNumber("scale_ih", .5), new AtenNumber("scale_hh", .25),
            new AtenInteger("zero_point_ih", 1), new AtenInteger("zero_point_hh", -2)));
    private static FxRegion Pair => new(0, 8, [Pack(2), Pack(3), new(FxOp.Aten, 0, Call: Cell)], [10]);
    private static FxBinding Bind(FxRegion region) => FxBinding.ForExecution(region, Inputs(), 1 << 20, false, default);

    [Fact]
    public void RecurrentProjectionUsesTheSameQuantizedLinearPathTwice()
    {
        var binding = Bind(Pair);
        var ops = binding.Program.Steps.Select(s => Assert.IsType<MatrixRoutine>(s.Operation).Function);
        Assert.Equal(new[] { MatrixFunction.DynamicInt8, MatrixFunction.DynamicInt8, MatrixFunction.ReluCell }, ops);
        var wire = RegionModel.CompileCpu(binding.Program, default);
        var restored = RegionModel.ReadCpu(ModelProto.Parser.ParseFrom(wire), wire, 1 << 20, default);
        var output = RegionRuntime.ManagedOnly.Execute(restored, binding.Data, default, default).Tensors[0];
        Assert.Equal(new float[] { 255 * (.5f + 7 * .25f) - 1, 255 * (3 * .5f + 9 * .25f) - 2 },
            MemoryMarshal.Cast<byte, float>(output).ToArray());
    }

    [Fact]
    public void HandlesCannotBeImportedObservedReusedOrSwapped()
    {
        static void Reject(FxRegion region)
        {
            var failure = Record.Exception(() => Bind(region));
            Assert.True(failure is InvalidDataException or NotSupportedException);
        }
        Reject(Pair with { Outputs = [8, 10] });
        Reject(Pair with { Steps = [Pack(3), Pack(2), Pair.Steps[2]] });
        Reject(Pair with { Steps = [.. Pair.Steps, new(FxOp.Aten, 9, Call: new("clone", "", [9], new()))], Outputs = [10, 11] });
        Reject(Pair with { Steps = [Pack(2), Pack(3), new(FxOp.Aten, 0,
            Call: Cell with { Slots = [0, 1, 2, 3, 4, 5, 3, 9, 6, 7] })] });
        Reject(Pair with { Steps = [Pack(2), Pack(3), new(FxOp.Aten, 0,
            Call: Cell with { Name = "quantized_gru_cell" })] });
        Reject(Pair with { Steps = [Pack(2), Pack(3), new(FxOp.Aten, 0,
            Call: Cell with { Name = "quantized_lstm_cell" })] });
        var bad = Inputs();
        bad[7].Data[0]++;
        Assert.Throws<InvalidDataException>(() =>
            FxBinding.ForExecution(Pair, bad, 1 << 20, false, default));

        // A worker must also reject the same corrupt offset if a buffer changes
        // after successful binding, before the matrix product is dispatched.
        var bound = Bind(Pair);
        var data = bound.Data.ToArray();
        int offsets = bound.Program.Steps[1].Inputs[2];
        Assert.Equal(Inputs()[7].Data, data[offsets]);
        data[offsets] = bad[7].Data;
        Assert.Throws<InvalidDataException>(() =>
            RegionRuntime.ManagedOnly.Execute(bound.Program, data, default, default));
    }

    [Theory]
    [InlineData(MatrixFunction.GruCell, 0)]
    [InlineData(MatrixFunction.LstmCell, 0)]
    [InlineData(MatrixFunction.LstmCell, 1)]
    public void GateBudgetIncludesBoundedScratchAndNumericalTail(MatrixFunction function, int projection)
    {
        bool lstm = function == MatrixFunction.LstmCell;
        int n = MatrixLayout.GateTile + 9, columns = n * (lstm ? 4 : 3);
        var op = new MatrixRoutine(function, projection);
        TensorSpec affine = new(ScalarType.Float32, [2, columns]), state = new(ScalarType.Float32, [2, n]);
        TensorSpec[] inputs = lstm ? [affine, affine, state, state] : [affine, affine, state];
        var layout = new MatrixLayout(op, inputs);
        Assert.Equal((lstm ? 1L : 2L) * sizeof(float) * MatrixLayout.GateTile, layout.Workspace);
        var step = new RegionStep(op, [.. Enumerable.Range(0, inputs.Length)]);
        long total = inputs.Sum(t => (long)t.Bytes) + state.Bytes + layout.Workspace;
        Assert.Throws<InvalidDataException>(() => new Region(inputs, [step], [inputs.Length], total - 1));
        var region = new Region(inputs, [step], [inputs.Length], total);
        byte[][] data = [.. inputs.Select(t => new byte[t.Bytes])];
        float[] initial = [.. Enumerable.Range(0, 2 * n).Select(i => (i % 71 - 35) / 32f)];
        data[^1] = MemoryMarshal.AsBytes(initial.AsSpan()).ToArray();
        var result = RegionRuntime.ManagedOnly.Execute(region, data, default, default).Tensors[0];
        var y = MemoryMarshal.Cast<byte, float>(result);
        for (int i = 0; i < y.Length; ++i)
        {
            float expected = initial[i] * .5f;
            if (lstm && projection == 0) expected = .5f * MathF.Tanh(expected);
            Assert.InRange(Math.Abs(y[i] - expected), 0, 2e-6f);
        }
    }
}

