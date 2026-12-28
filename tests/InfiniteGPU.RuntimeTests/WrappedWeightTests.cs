using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using Onnx;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed class WrappedWeightTests
{
    private const int K = 67;
    private static FxTensor F(int[] dimensions, params float[] values) =>
        new(FxElementType.Float32, dimensions, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
    private static FxTensor Z(long value) => new(FxElementType.Int64, [], BitConverter.GetBytes(value));
    private static FxTensor[] Inputs() =>
    [
        F([2, K], [.. Enumerable.Range(0, 2 * K).Select(i => (i % 5 - 2) * .125f)]), F([], .25f), Z(20),
        F([3, K], [.. Enumerable.Range(0, 3 * K).Select(i => (i % 7 - 3) * .5f)]), F([], .5f), Z(-1),
        F([3], -1, 0, .5f), F([], .25f), Z(50)
    ];

    private static FxStep Product(int slot, int n = 3) => new(FxOp.Aten, 0,
        Call: new("_wrapped_quantized_linear_prepacked", "", [0, 1, 2, slot, 7, 8],
            new(new AtenInteger("out_channel", n))));
    private static FxStep Pack => new(FxOp.Aten, 3,
        Call: new("_wrapped_linear_prepack", "", [3, 4, 5, 6], new()));
    private static FxRegion Pair => new(0, 9, [Pack, Product(9)], [10]);

    private static byte[] Evaluate(FxTensor[] inputs, bool vectorize)
    {
        var binding = FxBinding.ForExecution(Pair, inputs, 1 << 20, false, default);
        var step = Assert.Single(binding.Program.Steps);
        var matrix = Assert.IsType<MatrixRoutine>(step.Operation);
        var layout = new MatrixLayout(matrix, [.. binding.Program.Values.Take(9)]);
        Assert.Equal(K * (3L + 1) + 3L * sizeof(int), layout.Workspace);
        byte[] output = new byte[layout.Output.Bytes];
        ManagedLinearAlgebra.WrappedWeightProduct(layout, [.. inputs.Select(x => (ReadOnlyMemory<byte>)x.Data)],
            output, default, vectorize);
        return output;
    }

    [Fact]
    public void LogicalActivationAndWeightInputsArePortableAndTheTailMatches()
    {
        var values = Inputs();
        var binding = FxBinding.ForExecution(Pair, values, 1 << 20, false, default);
        Assert.Equal(MatrixFunction.WrappedInt8, Assert.IsType<MatrixRoutine>(binding.Program.Steps[0].Operation).Function);
        Assert.Equal(Enumerable.Range(0, 9).ToArray(), binding.Program.Steps[0].Inputs.ToArray());
        var wire = RegionModel.CompileCpu(binding.Program, default);
        var restored = RegionModel.ReadCpu(ModelProto.Parser.ParseFrom(wire), wire, 1 << 20, default);
        Assert.Equal(binding.Program.Steps[0].Operation, restored.Steps[0].Operation);
        var exact = RegionRuntime.ManagedOnly.Execute(restored, binding.Data, default, default).Tensors[0];
        Assert.Equal(exact, Evaluate(values, true));
        Assert.Equal(exact, Evaluate(values, false));
        Assert.Throws<InvalidDataException>(() =>
            FxBinding.ForExecution(Pair, values, binding.Program.TensorBytes - 1, false, default));
    }

    [Fact]
    public void RejectsForeignHandlesEscapingLayoutsWrongChannelCountsAndTypes()
    {
        var values = Inputs();
        void Reject(FxRegion graph)
        {
            var failure = Record.Exception(() => FxBinding.ForExecution(graph, values, 1 << 20, false, default));
            Assert.True(failure is NotSupportedException or InvalidDataException);
        }
        Reject(Pair with { Outputs = [9, 10] });
        Reject(Pair with { Steps = [Pack, Product(3)] });
        Reject(Pair with { Steps = [Pack, Product(9, 4)] });
        Reject(Pair with { Steps = [Pack], Outputs = [9] });
        Reject(Pair with { Steps = [Pack, Product(9), Product(9)], Outputs = [10, 11] });
        values[2] = F([], 1);
        Reject(Pair);
    }

    [Fact]
    public void MalformedAffineInputsAndSaturatingPackedPairsAreRefused()
    {
        void Reject(int slot, FxTensor input)
        {
            var values = Inputs();
            values[slot] = input;
            Assert.Throws<InvalidDataException>(() => Evaluate(values, true));
        }
        Reject(1, F([], 0));
        Reject(2, Z(-1));
        Reject(5, Z(-129));
        Reject(7, F([], float.PositiveInfinity));
        Reject(8, Z(256));
        Reject(3, F([3, K], [.. Enumerable.Repeat(50f, 3 * K)]));
        Reject(6, F([3], float.NaN, 0, 0));
    }
}

