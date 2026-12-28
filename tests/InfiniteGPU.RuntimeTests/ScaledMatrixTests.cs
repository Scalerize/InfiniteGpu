using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class ScaledMatrixTests
{
    private static readonly MatrixRoutine Grouped = new(MatrixFunction.GroupedFloat8);

    private static TensorSpec[] GroupedPorts() =>
        [new(ScalarType.Float8E4M3FN, [2,16,32]), new(ScalarType.Float8E4M3FN, [2,32,16]),
            new(ScalarType.Float32, [2,16]), new(ScalarType.Float32, [2,16])];

    [Fact]
    public void AllE4M3CodesHaveTheExpectedValueAndSign()
    {
        for (int code = 0; code <= 255; ++code)
        {
            float value = ManagedLinearAlgebra.ExpandE4M3FN((byte)code);
            Assert.Equal((uint)code >> 7, BitConverter.SingleToUInt32Bits(value) >> 31);
            if ((code & 127) == 127)
            {
                Assert.True(float.IsNaN(value));
                continue;
            }
            int exponent = (code >> 3) & 15;
            float mantissa = (exponent == 0 ? 0f : 1f) + (code & 7) / 8f;
            float magnitude = MathF.ScaleB(mantissa, Math.Max(exponent, 1) - 7);
            Assert.Equal(magnitude, MathF.Abs(value));
        }
    }

    [Fact]
    public void BFloat16RoundsToEvenAndKeepsSignedZerosInfinitiesAndNaNs()
    {
        static int Encode(uint bits) => ManagedLinearAlgebra.RoundBFloat(BitConverter.UInt32BitsToSingle(bits));
        Assert.Equal(0x0000, Encode(0));
        Assert.Equal(0x8000, Encode(0x80000000));
        Assert.Equal(0x3f80, Encode(0x3f808000));
        Assert.Equal(0x3f81, Encode(0x3f808001));
        Assert.Equal(0x3f82, Encode(0x3f818000));
        Assert.Equal(0x7f80, Encode(0x7f800000));
        Assert.Equal(0xff80, Encode(0xff800000));
        Assert.Equal(0x7fc0, Encode(0x7f800001));
        Assert.Equal(0xffc0, Encode(0xff800001));
    }

    [Fact]
    public void BoundedPanelsAndLowPrecisionPortsAreRecheckedWhenTheProgramIsDecoded()
    {
        TensorSpec[] specs = GroupedPorts();
        var layout = new MatrixLayout(Grouped, specs);
        Assert.Equal(32L * 17 * sizeof(float), layout.Workspace);
        long limit = specs.Sum(x => (long)x.Bytes) + layout.Output.Bytes + layout.Workspace;
        RegionStep[] steps = [new(Grouped, [0,1,2,3])];
        Assert.Throws<InvalidDataException>(() => new Region(specs, steps, [4], limit - 1));
        var region = new Region(specs, steps, [4], limit);
        var wire = RegionModel.CompileCpu(region, default);
        var model = ModelProto.Parser.ParseFrom(wire);
        var restored = RegionModel.ReadCpu(model, wire, limit, default);
        Assert.Equal(ScalarType.Float8E4M3FN, restored.Values[0].Type);
        Assert.Equal(ScalarType.BFloat16, restored.Values[4].Type);
        var input = restored.Values[0].PhysicalPort();
        var output = restored.Values[4].PhysicalPort();
        Assert.Equal(ScalarType.UInt8, input.Type);
        Assert.Equal(ScalarType.UInt8, output.Type);
        Assert.True(input.Dimensions.AsSpan().SequenceEqual([2L,16,32]));
        Assert.True(output.Dimensions.AsSpan().SequenceEqual([2L,16,16,2]));
        model.Graph.Input[0].Type.Denotation = "";
        Assert.Throws<InvalidDataException>(() => RegionModel.ReadCpu(model, wire, limit, default));
    }

    [Fact]
    public void OrdinaryPortsExtraInputsAndUnsupportedPhasesCannotAcquireLowPrecisionRights()
    {
        TensorSpec[] specs = GroupedPorts();
        RegionStep[] steps = [new(Grouped, [0,1,2,3])];
        Assert.Throws<InvalidDataException>(() => new Region(specs, steps, [0,4], 1 << 20));
        Assert.Throws<InvalidDataException>(() => new Region([.. specs, specs[0]], steps, [5], 1 << 20));
        Assert.Throws<NotSupportedException>(() => new Region(specs, steps, [4], 1 << 20)
            { Phase = RegionPhase.Forward });
        Assert.Throws<InvalidDataException>(() => new Region([specs[0]],
            [new(new TensorOperation(OperationKind.Identity), [0])], [1], 1 << 20));
        specs[0] = specs[0].PhysicalPort();
        Assert.Throws<InvalidDataException>(() => new MatrixLayout(Grouped, specs));
        specs = GroupedPorts();
        specs[2] = new(ScalarType.Float32, [32]);
        Assert.Throws<InvalidDataException>(() => new MatrixLayout(Grouped, specs));
    }
}
