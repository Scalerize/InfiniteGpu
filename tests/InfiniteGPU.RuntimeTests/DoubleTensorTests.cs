using System.Runtime.InteropServices;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class DoubleTensorTests
{
    [Fact]
    public void TypedPortsPreserveAllShapesAndRejectUnexpectedWidthsOrForgedLayouts()
    {
        foreach (long[] shape in new long[][] { [], [3], [2,3], [1,2,1,1,1,1,1,1] })
        {
            var spec = new TensorSpec(ScalarType.Float64, shape);
            var physical = spec.PhysicalPort();
            Assert.Equal(ScalarType.UInt8, physical.Type);
            Assert.Equal(shape.Append(8L), physical.Dimensions);
            Assert.Equal(spec.Bytes, physical.Bytes);
            var operation = new DoubleArithmetic(DoubleFunction.Copy);
            var program = new Region([spec], [new(operation, [0])], [1], spec.Bytes * 2);
            var bytes = RegionModel.CompileCpu(program, default);
            var model = ModelProto.Parser.ParseFrom(bytes);
            var decoded = RegionModel.ReadCpu(model, bytes, program.TensorBytes, default);
            Assert.True(decoded.Values[0].Matches(spec));
            var buffer = Enumerable.Range(1, spec.Bytes).Select(i => (byte)(i * 3)).ToArray();
            RegionPackage.Validate(decoded, [buffer], default);
            Assert.Equal(buffer, Assert.Single(RegionRuntime.ManagedOnly.Execute(decoded, [buffer], default, default).Tensors));
            model.Graph.Input[0].Type.TensorType.Shape.Dim[^1].DimValue = 7;
            Assert.Throws<InvalidDataException>(() =>
                RegionModel.ReadCpu(model, model.ToByteArray(), program.TensorBytes, default));
        }
        Assert.Throws<InvalidDataException>(() => new TensorSpec(ScalarType.Float64, [1,1,1,1,1,1,1,1,1]));
        Assert.Throws<InvalidDataException>(() => new DoubleArithmetic(DoubleFunction.Base, double.NaN));
    }

    [Fact]
    public void SyntheticPrecisionProbesKeepDistinctTypedSourcesAndPromoteBeforeBroadcast()
    {
        var probes = ProbeKind.All().Where(p => p.PrecisionMethod.HasValue).ToArray();
        Assert.Equal(28, probes.Distinct().Count());
        foreach (var key in probes)
        {
            var probe = new CalibrationProbe(key, 9);
            Assert.Equal(key, ProbeKind.Of(probe.Program, probe.Program.Steps[0]));
            var (input, expected) = probe.Data(7);
            var result = RegionRuntime.ManagedOnly.Execute(probe.Program, input, default, default);
            Assert.Equal(expected, Assert.Single(result.Tensors));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(17)]
    [InlineData(1027)]
    public void Binary32ConversionAndBinary64SquareMatchScalarReferences(int count)
    {
        float[] points = [-0f, 0f, float.Epsilon, float.MaxValue, float.PositiveInfinity, float.NegativeInfinity,
            1.0000001f, -2f, float.NaN];
        float[] input = Enumerable.Range(0, count).Select(i => points[i % points.Length]).ToArray();
        var original = MemoryMarshal.AsBytes(input.AsSpan()).ToArray();
        var widened = new byte[count * 8];
        var squared = new byte[count * 8];
        var spec = new TensorSpec(ScalarType.Float64, [count]);
        ManagedArithmetic.Run(new DoubleArithmetic(DoubleFunction.Convert), [new(ScalarType.Float32, [count])],
            [original], spec, widened, default);
        ManagedArithmetic.Run(new DoubleArithmetic(DoubleFunction.Exponent, 2), [spec], [widened], spec, squared, default);
        for (int i = 0; i < count; ++i)
        {
            double value = input[i];
            Assert.Equal(BitConverter.DoubleToInt64Bits(value), MemoryMarshal.Cast<byte, long>(widened)[i]);
            Assert.Equal(BitConverter.DoubleToInt64Bits(value * value), MemoryMarshal.Cast<byte, long>(squared)[i]);
        }
    }

    [Fact]
    public void ForbidsImplicitPromotionsAndObservableDoubleMutations()
    {
        var tensor = new FxTensor(FxElementType.Float64, [2,3], new byte[48]);
        var clone = new FxStep(FxOp.Aten, 0, Call: new("clone", "", [0], new()));
        var region = new FxRegion(0, 1, [clone], [1]);
        var binding = FxBinding.ForExecution(region, [tensor], 96, false, default);
        binding.ValidateOutputs([tensor]);
        Assert.Throws<InvalidDataException>(() => binding.ValidateOutputs([tensor with { Shape = [6] }]));
        Assert.Throws<NotSupportedException>(() => FxBinding.ForExecution(region, [tensor], 96, true, default));
        var alias = new FxStep(FxOp.Aten, 0, Call: new("float_power_", "Scalar", [0],
            new(new AtenNumber("exponent", 2))));
        Assert.Throws<NotSupportedException>(() => FxBinding.ForExecution(region with { Steps = [alias] },
            [tensor], 96, false, default));
        Assert.Throws<NotSupportedException>(() => RegionShapes.Infer(new TensorOperation(OperationKind.Sin),
            [new(ScalarType.Float64, [2,3])]));
    }
}
