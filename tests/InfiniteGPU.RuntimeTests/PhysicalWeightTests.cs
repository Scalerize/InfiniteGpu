using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class PhysicalWeightTests
{
    [Fact]
    public void SeparateZeroPointsApplyBeforeScalingAndGroupsRemainIntactAcrossPanels()
    {
        const int group = 320, depth = 2 * group;
        var operation = new MatrixRoutine(MatrixFunction.WeightInt4Split) { Split = group };
        TensorSpec[] shapes = [new(ScalarType.Float32, [1,depth]), new(ScalarType.Int32, [1, depth / 8]),
            new(ScalarType.Float32, [2,1]), new(ScalarType.Int8, [2,1])];
        byte[][] data =
        [
            MemoryMarshal.AsBytes(Enumerable.Repeat(1f, depth).ToArray().AsSpan()).ToArray(),
            [.. Enumerable.Repeat((byte)0x74, depth / 2)],
            MemoryMarshal.AsBytes(new[] { .5f, 2f }.AsSpan()).ToArray(),
            [0xff,3]
        ];
        long budget = data.Sum(x => x.Length) + sizeof(float) * (1 + 256);
        RegionStep[] steps = [new(operation, [0,1,2,3])];
        Assert.Throws<InvalidDataException>(() => new Region(shapes, steps, [4], budget - 1));
        var program = new Region(shapes, steps, [4], budget);
        var wire = RegionModel.CompileCpu(program, default);
        var restored = RegionModel.ReadCpu(ModelProto.Parser.ParseFrom(wire), wire, budget, default);
        var actual = RegionRuntime.ManagedOnly.Execute(restored, data, default, default).Tensors[0];
        Assert.Equal(group * (6.5f * .5f + 2.5f * 2f), BitConverter.ToSingle(actual));
        Assert.Throws<InvalidDataException>(() => new MatrixLayout(operation with { Split = 16 }, shapes));
        shapes[3] = new(ScalarType.UInt8, [2,1]);
        Assert.Throws<InvalidDataException>(() => new MatrixLayout(operation, shapes));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SignedCutlassCodesKeepTheInterleavedColumnAndActivation(bool narrow)
    {
        const int k = 64, n = 64;
        var op = new MatrixRoutine(MatrixFunction.MixedProductRelu);
        int width = narrow ? n / 2 : n;
        TensorSpec[] shapes = [new(ScalarType.Float16, [1,k]), new(ScalarType.UInt8, [k,width]),
            new(ScalarType.Float16, [n]), new(ScalarType.Float16, [n])];
        var shape = new MatrixLayout(op, shapes);
        var weights = Enumerable.Repeat(narrow ? (byte)0x88 : (byte)128, k * width).ToArray();
        // Column zero, K=0 and K=8, then column one, K=0. All other codes are zero.
        weights[0] = narrow ? (byte)0x7b : (byte)131;
        if (!narrow) weights[1] = 127;
        weights[narrow ? 32 : 64] = narrow ? (byte)0x84 : (byte)124;
        var ones = MemoryMarshal.AsBytes(Enumerable.Repeat((Half)1, k).ToArray().AsSpan()).ToArray();
        var output = new byte[shape.Output.Bytes];
        ManagedLinearAlgebra.Run(op, shapes, [ones, weights, ones, ones], shape.Output, output, default);
        var result = MemoryMarshal.Cast<byte, Half>(output);
        Assert.Equal((Half)3, result[0]);
        Assert.Equal((Half)0, result[1]);
        Assert.Equal((Half)1, result[2]);
        Assert.Throws<InvalidDataException>(() => new MatrixLayout(op, shapes[..3]));
        shapes[1] = new(ScalarType.UInt8, [k,width - 1]);
        Assert.Throws<InvalidDataException>(() => new MatrixLayout(op, shapes));
    }
}
