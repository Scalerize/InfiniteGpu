using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using Onnx;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed class StructuredMatrixTests
{
    private static readonly TensorSpec Matrix = new(ScalarType.Int8, [32, 64]);
    private static readonly MatrixRoutine Pack = new(MatrixFunction.PackStructured);
    private static readonly MatrixRoutine Indices = new(MatrixFunction.PackStructured, 1);
    private static readonly MatrixRoutine Multiply = new(MatrixFunction.StructuredProduct);

    private static byte[] Run(MatrixRoutine op, TensorSpec[] inputs, params ReadOnlyMemory<byte>[] data)
    {
        var shape = new MatrixLayout(op, inputs);
        var bytes = new byte[shape.Output.Bytes];
        ManagedLinearAlgebra.Run(op, inputs, data, shape.Output, bytes, default);
        return bytes;
    }

    [Fact]
    public void StrictGroupsRoundTripWithSignedBytesAndRejectCorruptPairs()
    {
        byte[] dense = new byte[Matrix.Bytes];
        for (int i = 0; i < dense.Length; i += 4)
        {
            dense[i + 1] = 128;
            dense[i + 3] = 127;
        }
        byte[] values = Run(Pack, [Matrix], dense);
        byte[] words = Run(Indices, [Matrix], dense);
        Assert.All(words, value => Assert.Equal(0xdd, value));
        Assert.Equal(128, values[0]);
        Assert.Equal(127, values[1]);
        TensorSpec[] ports = [new(ScalarType.Int8, [32,32]), new(ScalarType.Int32, [32,2]), new(ScalarType.Int8, [64,80])];
        byte[] b = [.. Enumerable.Repeat((byte)1, 64 * 80)];
        byte[] product = Run(Multiply, ports, values, words, b);
        Assert.All(MemoryMarshal.Cast<byte, int>(product).ToArray(), value => Assert.Equal(-16, value));
        foreach (byte invalid in new byte[] { 0x00, 0x55, 0x0b, 0xff })
        {
            words[^1] = invalid;
            Assert.Throws<InvalidDataException>(() => Run(Multiply, ports, values, words, b));
        }
        dense[0] = 1;
        Assert.Throws<InvalidDataException>(() => Run(Pack, [Matrix], dense));
        dense[0] = dense[1] = 0;
        Assert.Throws<InvalidDataException>(() => Run(Indices, [Matrix], dense));
    }

    [Fact]
    public void PanelsAreBoundedAndShapesMustMatchTheInterleavedLayout()
    {
        var op = new MatrixRoutine(MatrixFunction.StructuredLinear);
        TensorSpec[] ports = [new(ScalarType.Int8, [32, 32]), new(ScalarType.Int32, [32, 2]), new(ScalarType.Int8, [80, 64])];
        var layout = new MatrixLayout(op, ports);
        Assert.Equal(64L * (64 + sizeof(int)), layout.Workspace);
        Assert.Equal(0L, new MatrixLayout(Multiply, [ports[0], ports[1], new(ScalarType.Int8, [64, 80])]).Workspace);
        Assert.Throws<InvalidDataException>(() => new MatrixLayout(op, [ports[0], new(ScalarType.Int32, [16, 4]), ports[2]]));
        Assert.Throws<InvalidDataException>(() => new MatrixLayout(Pack, [new(ScalarType.Int8, [16, 96])]));
        Assert.Throws<InvalidDataException>(() => new MatrixLayout(Pack, [new(ScalarType.Int8, [16, 131136])]));
        Assert.Throws<InvalidDataException>(() => new MatrixLayout(Pack, [new(ScalarType.UInt8, [16, 64])]));
    }

    [Fact]
    public void VendorTileHasExactlyOneConsumerAndNeverCrossesTheWire()
    {
        FxTensor[] input = [new(FxElementType.Int8, [32, 64], new byte[32 * 64]),
            new(FxElementType.Int8, [64, 16], [.. Enumerable.Repeat((byte)1, 64 * 16)])];
        for (int i = 0; i < input[0].Data.Length; i += 4)
            input[0].Data[i + 1] = input[0].Data[i + 2] = 3;
        var pack = new FxStep(FxOp.Aten, 0, Call: new("_cslt_compress", "", [0], new()));
        var multiply = new FxStep(FxOp.Aten, 2, Call: new("_cslt_sparse_mm", "", [2, 1],
            new(new AtenType("out_dtype", ScalarType.Int32))));
        FxRegion plan = new(0, 2, [pack, multiply], [3]);
        var binding = FxBinding.ForExecution(plan, input, 1 << 20, false, default);
        Assert.Equal(MatrixFunction.PairedStructuredProduct,
            Assert.IsType<MatrixRoutine>(Assert.Single(binding.Program.Steps).Operation).Function);
        var wire = RegionModel.CompileCpu(binding.Program, default);
        var restored = RegionModel.ReadCpu(ModelProto.Parser.ParseFrom(wire), wire, 1 << 20, default);
        var result = RegionRuntime.ManagedOnly.Execute(restored, binding.Data, default, default).Tensors[0];
        Assert.All(MemoryMarshal.Cast<byte, int>(result).ToArray(), value => Assert.Equal(96, value));
        Assert.Throws<NotSupportedException>(() => FxBinding.ForExecution(plan with { Outputs = [2, 3] }, input, 1 << 20, false, default));
        var unrelated = multiply with { Input = 0, Call = multiply.Call! with { Slots = [0, 1] } };
        Assert.Throws<NotSupportedException>(() => FxBinding.ForExecution(plan with { Steps = [unrelated], Outputs = [2] },
            input, 1 << 20, false, default));
        Assert.Throws<NotSupportedException>(() => FxBinding.ForExecution(plan with { Steps = [pack, multiply, multiply], Outputs = [3, 4] },
            input, 1 << 20, false, default));
    }
}
