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

public sealed class ByteWeightTests
{
    private static FxTensor F(int[] dimensions, params float[] values) =>
        new(FxElementType.Float32, dimensions, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
    private static FxTensor[] Inputs() =>
    [
        F([2, 4], 0, 0, 0, 0, 0, 1, 2, 255),
        new(FxElementType.Int8, [2, 4], [1, 2, 3, 4, 0xff, 2, 0xfd, 4]),
        new(FxElementType.Int32, [2], MemoryMarshal.AsBytes((ReadOnlySpan<int>)[6, -2]).ToArray()),
        F([2], 1, -3)
    ];
    private static FxStep Pack => new(FxOp.Aten, 1, Call: new("fbgemm_pack_quantized_matrix", "KN", [1],
        new(new AtenInteger("K", 4), new AtenInteger("N", 2))));
    private static FxStep Product => new(FxOp.Aten, 0, Call: new("fbgemm_linear_int8_weight", "", [0, 1, 4, 2, 3],
        new(new AtenNumber("weight_scale", .5), new AtenInteger("weight_zero_point", 1))));
    private static FxRegion Pair => new(0, 4, [Pack, Product], [5]);

    [Fact]
    public void LogicalWeightsAndTypedParametersRoundTripWithOneTemporaryRow()
    {
        var binding = FxBinding.ForExecution(Pair, Inputs(), 1 << 20, false, default);
        var step = Assert.Single(binding.Program.Steps);
        var operation = Assert.IsType<MatrixRoutine>(step.Operation);
        Assert.Equal(MatrixFunction.DynamicInt8, operation.Function);
        Assert.Equal(new[] { 0, 1, 2, 3, 4, 5 }, step.Inputs.ToArray());
        var layout = new MatrixLayout(operation, [.. binding.Program.Values.Take(6)]);
        Assert.Equal(4L, layout.Workspace);
        Assert.Equal(ScalarType.Float32, binding.Program.Values[4].Type);
        Assert.Equal(ScalarType.Int32, binding.Program.Values[5].Type);
        var wire = RegionModel.CompileCpu(binding.Program, default);
        var restored = RegionModel.ReadCpu(ModelProto.Parser.ParseFrom(wire), wire, 1 << 20, default);
        Assert.Equal(operation, restored.Steps[0].Operation);
        var result = RegionRuntime.ManagedOnly.Execute(restored, binding.Data, default, default).Tensors[0];
        Assert.Equal(new float[] { 1, -3, 386, 376 }, MemoryMarshal.Cast<byte, float>(result).ToArray());
        long required = binding.Program.Values.Sum(x => (long)x.Bytes) + layout.Workspace;
        Assert.Throws<InvalidDataException>(() =>
            new InfiniteGPU.Runtime.TensorRegion([.. binding.Program.Values.Take(6)], [step], [6], required - 1));
    }

    [Fact]
    public void ForeignHandlesMismatchedParametersAndEscapingPacksAreRefused()
    {
        static void Reject(FxRegion region)
        {
            try { _ = FxBinding.ForExecution(region, Inputs(), 1 << 20, false, default); }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException) { return; }
            throw new InvalidDataException("A packed object escaped its validated producer.");
        }
        Reject(Pair with { Outputs = [4, 5] });
        Reject(Pair with { Steps = [Pack], Outputs = [4] });
        Reject(Pair with { Steps = [Pack, Product with { Call = Product.Call! with { Slots = [0, 2, 4, 2, 3] } }] });
        Reject(Pair with { Steps = [Pack, Product with { Call = Product.Call! with { Slots = [0, 1, 2, 2, 3] } }] });
        Reject(Pair with { Steps = [Pack with { Call = Pack.Call! with
            { Arguments = new(new AtenInteger("K", 2), new AtenInteger("N", 4)) } }, Product] });
        Reject(Pair with { Steps = [Pack, Product with { Call = Product.Call! with
            { Arguments = new(new AtenNumber("weight_scale", .5), new AtenInteger("weight_zero_point", 129)) } }] });
        Reject(Pair with { Steps = [Pack, Product with { Call = Product.Call! with
            { Arguments = new(new AtenNumber("weight_scale", 0), new AtenInteger("weight_zero_point", 1)) } }] });
    }

    [Fact]
    public void RefuseOverflowingPairsBadOffsetsAndInvalidReplayParametersBeforeWriting()
    {
        var binding = FxBinding.ForExecution(Pair, Inputs(), 1 << 20, false, default);
        var step = Assert.Single(binding.Program.Steps);
        var operation = Assert.IsType<MatrixRoutine>(step.Operation);
        var layout = new MatrixLayout(operation, [.. binding.Program.Values.Take(6)]);
        var data = binding.Data.Select(bytes => (ReadOnlyMemory<byte>)bytes).ToArray();
        byte[] destination = new byte[layout.Output.Bytes];
        void Run(CancellationToken token) => ManagedLinearAlgebra.ByteWeightProduct(layout, data, destination, token);
        Assert.Throws<OperationCanceledException>(() => Run(new(true)));
        data[5] = BitConverter.GetBytes(-129);
        Assert.Throws<InvalidDataException>(() => Run(default));
        data[5] = BitConverter.GetBytes(1);
        data[2] = new byte[8];
        Assert.Throws<InvalidDataException>(() => Run(default));
        data[1] = new byte[] { 64, 65, 3, 4, 0xff, 2, 0xfd, 4 };
        data[2] = MemoryMarshal.AsBytes((ReadOnlySpan<int>)[132, -2]).ToArray();
        Assert.Throws<InvalidDataException>(() => Run(default));
        Assert.Equal(new byte[destination.Length], destination);
        const int excessive = int.MaxValue / (256 * 255) + 1;
        Assert.Throws<InvalidDataException>(() => new MatrixLayout(operation,
            [new(ScalarType.Float32, [1, excessive]), new(ScalarType.Int8, [1, excessive]),
             new(ScalarType.Int32, [1]), new(ScalarType.Float32, [1]),
             new(ScalarType.Float32, []), new(ScalarType.Int32, [])]));
    }

    [Fact]
    public void ProductsMatchTheScalarReferenceAcrossVectorBoundaries()
    {
        foreach (int k in new[] { 1, Vector<byte>.Count - 1, Vector<byte>.Count, Vector<byte>.Count + 1, 4099,
            int.MaxValue / (256 * 255) })
        {
            var op = new MatrixRoutine(MatrixFunction.DynamicInt8);
            var shape = new MatrixLayout(op, [new(ScalarType.Float32, [2, k]), new(ScalarType.Int8, [1, k]),
                new(ScalarType.Int32, [1]), new(ScalarType.Float32, [1]),
                new(ScalarType.Float32, []), new(ScalarType.Int32, [])]);
            float[] activation = [.. Enumerable.Range(0, 2 * k).Select(i => (i % 79 - 23) * .75f)];
            ReadOnlyMemory<byte>[] data =
            [
                MemoryMarshal.AsBytes(activation.AsSpan()).ToArray(), Enumerable.Repeat((byte)64, k).ToArray(),
                BitConverter.GetBytes(k * (64 + 128)), BitConverter.GetBytes(.25f),
                BitConverter.GetBytes(.125f), BitConverter.GetBytes(-128)
            ];
            byte[] expected = new byte[shape.Output.Bytes], actual = new byte[expected.Length];
            ManagedLinearAlgebra.ByteWeightProduct(shape, data, expected, default, false);
            ManagedLinearAlgebra.ByteWeightProduct(shape, data, actual, default);
            Assert.Equal(expected, actual);
        }
    }
}
