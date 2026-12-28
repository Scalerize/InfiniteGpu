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

public sealed class DynamicWeightTests
{
    private static FxTensor F(int[] dimensions, params float[] values) =>
        new(FxElementType.Float32, dimensions, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
    private static FxTensor[] Inputs() =>
    [
        F([2, 4], 0, 0, 0, 0, 0, 1, 2, 255),
        new(FxElementType.UInt8, [2, 2], [0x99, 0x99, 0x78, 0x78]),
        F([2], .5f, .25f),
        F([2], 1, -3)
    ];
    private static FxStep Pack => new(FxOp.Aten, 1, Call: new("_dyn_quant_pack_4bit_weight", "", [1, 2, 3], Settings()));
    private static FxStep Product => new(FxOp.Aten, 0, Call: new("_dyn_quant_matmul_4bit", "", [0, 4], Settings()));
    private static AtenArguments Settings(int group = 4) => new(new AtenInteger("block_size", group),
        new AtenInteger("in_features", 4), new AtenInteger("out_features", 2));
    private static FxRegion Pair => new(0, 4, [Pack, Product], [5]);

    [Fact]
    public void LogicalFp32ProductNeverPublishesTheDeviceTile()
    {
        var x = new float[32];
        x[0] = 2;
        x[1] = -3;
        FxTensor[] input = [F([1, 32], x), new(FxElementType.UInt8, [16, 16], [.. Enumerable.Repeat((byte)0xab, 256)]),
            F([1, 16, 2], [.. Enumerable.Range(0, 32).Select(i => i % 2 == 0 ? .5f : 1f)])];
        var pack = new FxStep(FxOp.Aten, 1, Call: new("_convert_weight_to_int4pack", "", [1],
            new(new AtenInteger("innerKTiles", 2))));
        var product = new FxStep(FxOp.Aten, 0, Call: new("_weight_int4pack_mm", "", [0, 3, 2],
            new(new AtenInteger("qGroupSize", 32))));
        FxRegion plan = new(0, 3, [pack, product], [4]);
        var binding = FxBinding.ForExecution(plan, input, 1 << 20, false, default);
        var step = Assert.Single(binding.Program.Steps);
        var layout = new MatrixLayout(Assert.IsType<MatrixRoutine>(step.Operation), [.. binding.Program.Values.Take(3)]);
        Assert.True(layout.HighNibbleFirst);
        Assert.Equal(128L, layout.Workspace);
        var wire = RegionModel.CompileCpu(binding.Program, default);
        var restored = RegionModel.ReadCpu(ModelProto.Parser.ParseFrom(wire), wire, 1 << 20, default);
        var result = RegionRuntime.ManagedOnly.Execute(restored, binding.Data, default, default).Tensors[0];
        Assert.Equal(Enumerable.Repeat(-3.5f, 16), MemoryMarshal.Cast<byte, float>(result).ToArray());
        Assert.Throws<NotSupportedException>(() => FxBinding.ForExecution(plan with { Outputs = [3, 4] },
            input, 1 << 20, false, default));
        var unrelated = product with { Call = product.Call! with { Slots = [0, 1, 2] } };
        Assert.Throws<NotSupportedException>(() => FxBinding.ForExecution(plan with { Steps = [unrelated], Outputs = [3] },
            input, 1 << 20, false, default));
        var partial = pack with { Call = pack.Call! with { Arguments = new(new AtenInteger("innerKTiles", 4)) } };
        Assert.Throws<NotSupportedException>(() => FxBinding.ForExecution(plan with { Steps = [partial, product] },
            input, 1 << 20, false, default));
    }

    [Fact]
    public void TransportContainsOnlyLogicalNibblePairsAndChargesTheRowScratch()
    {
        var binding = FxBinding.ForExecution(Pair, Inputs(), 1 << 20, false, default);
        var step = Assert.Single(binding.Program.Steps);
        var operation = Assert.IsType<MatrixRoutine>(step.Operation);
        Assert.Equal(MatrixFunction.DynamicInt4, operation.Function);
        Assert.Equal(new[] { 0, 1, 2, 3 }, step.Inputs.ToArray());
        var layout = new MatrixLayout(operation, [.. binding.Program.Values.Take(4)]);
        Assert.Equal(8L, layout.Workspace);
        var wire = RegionModel.CompileCpu(binding.Program, default);
        var restored = RegionModel.ReadCpu(ModelProto.Parser.ParseFrom(wire), wire, 1 << 20, default);
        Assert.Equal(operation, restored.Steps[0].Operation);
        var result = RegionRuntime.ManagedOnly.Execute(restored, binding.Data, default, default).Tensors[0];
        Assert.Equal(new float[] { 1, -3, 130, -67 }, MemoryMarshal.Cast<byte, float>(result).ToArray());
        long required = binding.Program.Values.Sum(x => (long)x.Bytes) + layout.Workspace;
        Assert.Throws<InvalidDataException>(() =>
            new InfiniteGPU.Runtime.TensorRegion([.. binding.Program.Values.Take(4)], [step], [4], required - 1));
    }

    [Fact]
    public void OpaqueOrUnrelatedBuffersAndMismatchedParametersAreRejected()
    {
        static void Reject(FxRegion region, FxTensor[]? inputs = null)
        {
            try { _ = FxBinding.ForExecution(region, inputs ?? Inputs(), 1 << 20, false, default); }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException) { return; }
            throw new InvalidDataException("A packed buffer escaped its validated producer.");
        }
        Reject(Pair with { Outputs = [4, 5] });
        Reject(Pair with { Steps = [Pack], Outputs = [4] });
        var foreign = Product with { Call = Product.Call! with { Slots = [0, 1] } };
        Reject(Pair with { Steps = [foreign], Outputs = [4] });
        Reject(Pair with { Steps = [Pack, Product with { Call = Product.Call! with { Arguments = Settings(2) } }] });
        var source = Inputs();
        source[1] = source[1] with { Type = FxElementType.Int8 };
        Reject(Pair, source);
        source = Inputs();
        source[2] = F([1], .1f);
        Reject(Pair, source);
    }

    [Fact]
    public void InvalidParametersAndWorkOutsideTheAccumulatorBoundsNeverExecute()
    {
        var op = new MatrixRoutine(MatrixFunction.DynamicInt4) { Split = 4 };
        var inputs = Inputs();
        var binding = FxBinding.ForExecution(Pair, inputs, 1 << 20, false, default);
        TensorSpec[] shapes = [.. binding.Program.Values.Take(4)];
        var data = Array.ConvertAll(inputs, x => (ReadOnlyMemory<byte>)x.Data);
        void Run(CancellationToken token) => ManagedLinearAlgebra.Run(op, shapes, data,
            binding.Program.Values[4], new byte[16], token);
        Assert.Throws<OperationCanceledException>(() => Run(new(true)));
        data[2] = F([2], float.NaN, 1).Data;
        Assert.Throws<InvalidDataException>(() => Run(default));
        data[2] = inputs[2].Data;
        data[0] = F([2, 4], 1, 2, float.PositiveInfinity, 4, 0, 0, 0, 0).Data;
        Assert.Throws<InvalidDataException>(() => Run(default));
        const int excessive = 1 << 21;
        Assert.Throws<InvalidDataException>(() => new MatrixLayout(op with { Split = excessive },
            [new(ScalarType.Float32, [1, excessive]), new(ScalarType.UInt8, [1, excessive / 2]),
             new(ScalarType.Float32, [1])]));
    }

    [Fact]
    public void WidenedNibbleProductsMatchTheScalarReferenceAtEveryVectorBoundary()
    {
        foreach (int length in new[] { 1, Vector<byte>.Count - 1, Vector<byte>.Count, Vector<byte>.Count + 1,
            64, 4099, 65536 })
        {
            byte[] codes = new byte[length];
            short[] even = new short[length], odd = new short[length];
            int expected = 0;
            for (int i = 0; i < length; ++i)
            {
                codes[i] = (byte)(i & 255);
                even[i] = (short)(255 - i % 511);
                odd[i] = (short)(i % 511 - 255);
                expected += (i % 16 - 8) * even[i] + (i / 16 % 16 - 8) * odd[i];
            }
            Assert.Equal(expected, ManagedLinearAlgebra.NibbleProduct(codes, even, odd, default, false));
            Assert.Equal(expected, ManagedLinearAlgebra.NibbleProduct(codes, even, odd, default));
        }
    }
}
