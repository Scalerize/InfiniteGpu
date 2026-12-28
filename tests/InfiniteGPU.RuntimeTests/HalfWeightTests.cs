using System.Numerics;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using Onnx;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed class HalfWeightTests
{
    private static FxTensor F(int[] dimensions, params float[] values) =>
        new(FxElementType.Float32, dimensions, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
    private static FxTensor[] Inputs() =>
    [
        F([2, 3], 1, 0, 0, 0, 1, 1),
        F([2, 3], 75000, 2, 3, -80000, -2, 1),
        F([2], 1, -3)
    ];
    private static FxStep Clone(int slot) => new(FxOp.Aten, slot, Call: new("clone", "", [slot], new()));
    private static FxStep Pack(int slot) => new(FxOp.Aten, slot, Call: new("fbgemm_pack_gemm_matrix_fp16", "", [slot], new()));
    private static FxStep Product(int slot) => new(FxOp.Aten, 0, Call: new("fbgemm_linear_fp16_weight", "", [0, slot, 2], new()));
    private static FxRegion Pair => new(0, 3, [Clone(1), Pack(3), Product(4)], [5]);

    [Fact]
    public void LogicalWeightsPreserveTheSourceAndAccountForTheScratchTile()
    {
        var input = Inputs();
        var binding = FxBinding.ForExecution(Pair, input, 1 << 20, false, default);
        var step = Assert.Single(binding.Program.Steps);
        var operation = Assert.IsType<MatrixRoutine>(step.Operation);
        Assert.Equal(MatrixFunction.WeightFp16, operation.Function);
        Assert.Equal(new[] { 0, 1, 2 }, step.Inputs.ToArray());
        var layout = new MatrixLayout(operation, [.. binding.Program.Values.Take(3)]);
        Assert.Equal(24L, layout.Workspace);
        var wire = RegionModel.CompileCpu(binding.Program, default);
        var restored = RegionModel.ReadCpu(ModelProto.Parser.ParseFrom(wire), wire, 1 << 20, default);
        Assert.Equal(operation, restored.Steps[0].Operation);
        var result = RegionRuntime.ManagedOnly.Execute(restored, binding.Data, default, default).Tensors[0];
        Assert.Equal(new float[] { 65505, -65507, 6, -4 }, MemoryMarshal.Cast<byte, float>(result).ToArray());
        Assert.Equal(Inputs()[1].Data, input[1].Data);
        long required = binding.Program.Values.Sum(x => (long)x.Bytes) + layout.Workspace;
        Assert.Throws<InvalidDataException>(() =>
            new InfiniteGPU.Runtime.TensorRegion([.. binding.Program.Values.Take(3)], [step], [3], required - 1));
    }

    [Fact]
    public void RejectsSharedWeightsForeignHandlesEscapingCopiesAndExternalWrites()
    {
        static void Reject(FxRegion region)
        {
            try { _ = FxBinding.ForExecution(region, Inputs(), 1 << 20, false, default); }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException) { return; }
            throw new InvalidDataException("A packed FP16 object escaped its validated producer.");
        }
        Reject(Pair with { Outputs = [3, 5] });
        Reject(Pair with { Outputs = [4, 5] });
        Reject(Pair with { Steps = [Pack(1), Product(3)], Outputs = [4] });
        Reject(Pair with { Steps = [Clone(1), Pack(3)], Outputs = [4] });
        Reject(Pair with { Steps = [Product(1)], Outputs = [3] });
        Reject(Pair with { Steps = [.. Pair.Steps, Clone(3)], Outputs = [5, 6] });
        Reject(Pair with { Steps = [.. Pair.Steps, Clone(4)], Outputs = [5, 6] });
        var written = new FxStep(FxOp.Aten, 0, Call: new("fbgemm_linear_fp16_weight", "out", [0, 4, 2, 0], new()));
        Reject(Pair with { Steps = [Clone(1), Pack(3), written, Clone(5)], Outputs = [6] });
    }

    [Fact]
    public void ScalarAndVectorProductsMatchAtTileBoundaries()
    {
        const int rows = 4, k = 17;
        int lanes = Vector<float>.Count;
        foreach (int n in new[] { 1, lanes - 1, lanes, lanes + 1, 16, 16 + lanes + 1, 33 })
        {
            var op = new MatrixRoutine(MatrixFunction.WeightFp16);
            var shape = new MatrixLayout(op, [new(ScalarType.Float32, [rows, k]), new(ScalarType.Float32, [n, k]),
                new(ScalarType.Float32, [n])]);
            Assert.Equal(Math.Min(n, MatrixLayout.HalfTile) * k * 4L, shape.Workspace);
            var weights = F([n, k], [.. Enumerable.Range(0, n * k).Select(i => (i % 31 - 13) / 7f)]);
            ReadOnlyMemory<byte>[] data =
            [
                F([rows, k], [.. Enumerable.Range(0, rows * k).Select(i => (i % 37 - 17) / 17f)]).Data,
                weights.Data,
                F([n], [.. Enumerable.Range(0, n).Select(i => i / 3f)]).Data
            ];
            byte[] expected = new byte[rows * n * 4], actual = new byte[expected.Length];
            ManagedLinearAlgebra.HalfWeightProduct(shape, data, expected, default, false);
            ManagedLinearAlgebra.HalfWeightProduct(shape, data, actual, default);
            Assert.Equal(expected, actual);
            Assert.Throws<OperationCanceledException>(() => ManagedLinearAlgebra.HalfWeightProduct(shape, data, actual, new(true)));
            MemoryMarshal.Cast<byte, float>(weights.Data)[0] = float.NaN;
            Assert.Throws<InvalidDataException>(() => ManagedLinearAlgebra.HalfWeightProduct(shape, data, actual, default));
        }
    }
}
