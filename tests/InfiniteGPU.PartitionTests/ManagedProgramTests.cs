using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime.Admission;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.PartitionTests;

public sealed class ManagedProgramTests
{
    private const int Budget = 1 << 20;
    private static readonly TensorSpec Matrix = new(ScalarType.Float32, [2, 2]);
    private static NamedOnnxValue Feed(string name, float[] values, params int[] dims) =>
        NamedOnnxValue.CreateFromTensor(name, new DenseTensor<float>(values, dims.Length == 0 ? [2, 2] : dims));

    private static Region Arithmetic(RegionPhase phase) => new([Matrix, Matrix],
        [new(new SpecialArithmetic(OperationKind.CopySign), [0, 1]),
         new(new SpecialArithmetic(OperationKind.IsClose, relativeTolerance: 0, absoluteTolerance: 0, equalNaN: true), [0, 2])],
        [3, 2], Budget) { Phase = phase };

    [Theory]
    [InlineData(RegionPhase.Inference)]
    [InlineData(RegionPhase.Forward)]
    [InlineData(RegionPhase.Backward)]
    public void ExpressionRetainsOutputOrderInputNamesAndPhase(RegionPhase phase)
    {
        var region = Arithmetic(phase);
        byte[] wire = RegionModel.CompileCpu(region, default);
        var admission = new ExecutionAdmission(wire, Budget, Budget, default, prepareDirectMl: true, prepareNpu: true);
        Assert.NotNull(admission.ManagedProgram);
        Assert.Null(admission.CommonModel);
        Assert.Null(admission.DirectMlModel);
        Assert.False(admission.DirectMlEligible);
        Assert.Equal(wire, RegionModel.CompileCpu(admission.ManagedProgram, default));
        var data = new[] { -3f, 4f, -0f, 7f };
        NamedOnnxValue[] inputs = [Feed("t1", [1f, 2f, -2f, -1f]), Feed("t0", data)];
        Assert.Throws<InvalidDataException>(() =>
            admission.ExecuteManaged(inputs, phase == RegionPhase.Forward ? RegionPhase.Backward : RegionPhase.Forward, default));
        var result = admission.ExecuteManaged(inputs, phase, default);
        var attempt = Assert.Single(result.Attempts);
        Assert.Equal(new ExecutionTarget(Processor.Cpu, "ManagedCpu"), attempt.Observed);
        Assert.Equal(attempt.Observed, attempt.Planned);
        Assert.Equal(phase, attempt.Phase);
        Assert.Equal(2, attempt.StepCount);
        Assert.Equal(32, attempt.InputBytes);
        Assert.Equal(20, attempt.OutputBytes);
        Assert.Equal("t3", result.Outputs[0].Name);
        Assert.Equal("t2", result.Outputs[1].Name);
        Assert.Equal(new[] { false, true, true, false }, Assert.IsType<bool[]>(result.Outputs[0].Data));
        var values = Assert.IsType<float[]>(result.Outputs[1].Data);
        Assert.Equal(new[] { 3f, 4f, -0f, -7f }, values);
        Assert.Equal(int.MinValue, BitConverter.SingleToInt32Bits(values[2]));
        Assert.Equal(-3f, data[0]);
        Assert.Equal(admission.Verify(inputs, default), result.WorkingBytes);

        inputs[0] = Feed("t1", [-1f, 2f, -2f, -1f], 4);
        Assert.Throws<InvalidDataException>(() => admission.ExecuteManaged(inputs, phase, default));
        inputs[0] = Feed("t0", [-1f, 2f, -2f, -1f]);
        Assert.Throws<ArgumentException>(() => admission.ExecuteManaged(inputs, phase, default));
        Assert.Throws<OperationCanceledException>(() => admission.Verify(inputs, new CancellationToken(true)));
    }

    [Fact]
    public void DenseFactorizationAndComplexFourierUseCheckedPhysicalPorts()
    {
        var inverse = new Region([Matrix], [new(new MatrixRoutine(MatrixFunction.Inverse), [0])], [1], Budget);
        var admission = new ExecutionAdmission(RegionModel.CompileCpu(inverse, default), Budget, Budget, default);
        var result = admission.ExecuteManaged([Feed("t0", [2f, 0f, 0f, 4f])], RegionPhase.Inference, default);
        Assert.Equal(new[] { .5f, 0f, 0f, .25f }, Assert.IsType<float[]>(Assert.Single(result.Outputs).Data));

        var transform = new FourierTransform(Spectrum.Full, FourierScale.None, false, [0], [4]);
        var fft = new Region([new(ScalarType.Complex64, [4])], [new(transform, [0])], [1], Budget);
        byte[] wire = RegionModel.CompileCpu(fft, default);
        var fourier = new ExecutionAdmission(wire, Budget, Budget, default);
        Assert.Equal(ScalarType.Complex64, fourier.ManagedProgram!.Values[0].Type);
        var actual = fourier.ExecuteManaged([Feed("t0", [1, 0, 0, 0, 0, 0, 0, 0], 4, 2)], RegionPhase.Inference, default);
        Assert.Equal([4, 2], Assert.IsType<int[]>(Assert.Single(actual.Outputs).Dimensions));
        Assert.Equal(new float[] { 1, 0, 1, 0, 1, 0, 1, 0 }, Assert.IsType<float[]>(actual.Outputs[0].Data));
    }

    [Fact]
    public void AffineSimulationPreservesScaleClippingAndTieBreaking()
    {
        var simulate = new AffineSimulation(null, -2, 2, 0, false, false, false, 1, 0.5f, 0);
        var region = new Region([Matrix], [new(simulate, [0])], [1], Budget);
        byte[] wire = RegionModel.CompileCpu(region, default);
        var admission = new ExecutionAdmission(wire, Budget, Budget, default);
        Assert.Equal(simulate, admission.ManagedProgram!.Steps[0].Operation);
        var result = admission.ExecuteManaged([Feed("t0", [-2, 0.25f, 0.75f, 2])], RegionPhase.Inference, default);
        Assert.Equal(new float[] { -1, 0, 1, 1 }, Assert.IsType<float[]>(Assert.Single(result.Outputs).Data));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IndependentWorkersPreservePackedChannelsAndRejectBadScales(bool signed)
    {
        var pack = new Region([Matrix, new(ScalarType.Float64, [2]), new(ScalarType.Int64, [2])],
            [new(new QuantizedTensorOperation(AffineFunction.ChannelQuantize, signed, channelAxis: 1), [0, 1, 2])],
            [3], Budget);
        byte[] wire = RegionModel.CompileCpu(pack, default);
        var encoder = new ExecutionAdmission(wire, Budget, Budget, default);
        double[] scales = [0.25, 0.5];
        byte[] scaleBytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(scales.AsSpan()).ToArray();
        long[] zeros = signed ? [-3L, -5L] : [100L, 123L];
        NamedOnnxValue[] data = [Feed("t0", [1f, 2f, -1f, 0.5f]),
            NamedOnnxValue.CreateFromTensor("t1", new DenseTensor<byte>(scaleBytes, [2, 8])),
            NamedOnnxValue.CreateFromTensor("t2", new DenseTensor<long>(zeros, [2]))];
        var encoded = encoder.ExecuteManaged(data, RegionPhase.Inference, default);
        var bytes = Assert.IsType<byte[]>(Assert.Single(encoded.Outputs).Data);
        Assert.Equal(36, bytes.Length);
        var unpack = new Region([pack.Values[3]],
            [new(new QuantizedTensorOperation(AffineFunction.Dequantize, signed), [0])], [1], Budget);
        var decoder = new ExecutionAdmission(RegionModel.CompileCpu(unpack, default), Budget, Budget, default);
        var feed = NamedOnnxValue.CreateFromTensor("t0", new DenseTensor<byte>(bytes, [bytes.Length]));
        var decoded = decoder.ExecuteManaged([feed], RegionPhase.Inference, default);
        Assert.Equal([1f, 2f, -1f, 0.5f], Assert.IsType<float[]>(Assert.Single(decoded.Outputs).Data));
        BitConverter.GetBytes(double.NaN).CopyTo(bytes, 16);
        Assert.Throws<InvalidDataException>(() => decoder.ExecuteManaged([feed], RegionPhase.Inference, default));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void QuantizedStorageRoundTripsAcrossIndependentWorkers(bool signed)
    {
        const double scale = 0.5;
        int offset = signed ? -3 : 125;
        var source = new TensorSpec(ScalarType.Float32, [1, 1, 4]);
        var pack = new Region([source],
            [new(new QuantizedTensorOperation(AffineFunction.Quantize, signed, scale, offset), [0])], [1], Budget);
        var encoder = new ExecutionAdmission(RegionModel.CompileCpu(pack, default), Budget, Budget, default);
        var packed = encoder.ExecuteManaged([Feed("t0", [1, 0.25f, 4, 3], 1, 1, 4)], RegionPhase.Inference, default);
        var bytes = Assert.IsType<byte[]>(Assert.Single(packed.Outputs).Data);
        Assert.Equal(20, bytes.Length);
        var pooling = new Pooling(OperationKind.MaxPool, [2], [2], [0], [1]);
        var reduce = new Region([pack.Values[1]],
            [new(new QuantizedTensorOperation(AffineFunction.MaxPool, signed, windows: pooling), [0]),
             new(new QuantizedTensorOperation(AffineFunction.Dequantize, signed), [1])], [2], Budget);
        byte[] wire = RegionModel.CompileCpu(reduce, default);
        var decoder = new ExecutionAdmission(wire, Budget, Budget, default);
        Assert.True(decoder.ManagedProgram!.Values[0].Matches(pack.Values[1]));
        var feed = NamedOnnxValue.CreateFromTensor("t0", new DenseTensor<byte>(bytes, [bytes.Length]));
        var unpacked = decoder.ExecuteManaged([feed], RegionPhase.Inference, default);
        Assert.Equal(new float[] { 1, 4 }, Assert.IsType<float[]>(Assert.Single(unpacked.Outputs).Data));
        var forged = ModelProto.Parser.ParseFrom(wire);
        forged.Graph.Input[0].Type.Denotation = "QINT8:1,1,5";
        Assert.Throws<InvalidDataException>(() => RegionModel.ReadCpu(forged, forged.ToByteArray(), Budget, default));
    }

    [Fact]
    public void ProbabilityLossAndItsGradientRoundTripWithIndependentWeights()
    {
        var loss = new ProbabilityLoss(OperationKind.BinaryProbabilityLoss, LossReduction.None, weighted: true);
        var gradient = new ProbabilityLoss(OperationKind.BinaryProbabilityGradient, LossReduction.None, weighted: true);
        var region = new Region([Matrix, Matrix, Matrix, Matrix],
            [new(loss, [0, 1, 2]), new(gradient, [3, 0, 1, 2])], [4, 5], Budget);
        byte[] wire = RegionModel.CompileCpu(region, default);
        var admission = new ExecutionAdmission(wire, Budget, Budget, default);
        Assert.Equal(loss, admission.ManagedProgram!.Steps[0].Operation);
        Assert.Equal(gradient, admission.ManagedProgram.Steps[1].Operation);
        var result = admission.ExecuteManaged([Feed("t0", [0.25f, 0.25f, 0.5f, 0.75f]),
            Feed("t1", [0, 1, 1, 0]), Feed("t2", [1.5f, 2, 1, 0.5f]), Feed("t3", [1, 1, 0.5f, 2])],
            RegionPhase.Backward, default);
        var values = Assert.IsType<float[]>(result.Outputs[0].Data);
        double[] expected = [-1.5 * Math.Log(0.75), -2 * Math.Log(0.25), -Math.Log(0.5), -0.5 * Math.Log(0.25)];
        for (int i = 0; i < expected.Length; ++i) Assert.Equal(expected[i], values[i], 6);
        Assert.Equal([2f, -8f, -1f, 4f], Assert.IsType<float[]>(result.Outputs[1].Data));
        var forged = ModelProto.Parser.ParseFrom(wire);
        forged.Graph.Node[0].Attribute.Single().Ints[1] = int.MaxValue;
        Assert.Throws<InvalidDataException>(() => RegionModel.ReadCpu(forged, forged.ToByteArray(), Budget, default));
    }

    [Fact]
    public void DeadBranchesAndUnusedFeedsCannotBeSent()
    {
        var copy = new SpecialArithmetic(OperationKind.CopySign);
        var dead = new Region([Matrix, Matrix], [new(copy, [0, 1]), new(copy, [1, 0])], [3], Budget);
        var unused = new Region([Matrix, Matrix, Matrix], [new(copy, [0, 1])], [3], Budget);
        Assert.Throws<InvalidDataException>(() => RegionModel.CompileCpu(dead, default));
        Assert.Throws<InvalidDataException>(() => RegionModel.CompileCpu(unused, default));
    }

    [Fact]
    public void AllMemoryIsReservedBeforeReadingTheFirstResult()
    {
        var wire = RegionModel.CompileCpu(Arithmetic(RegionPhase.Inference), default);
        var admission = new ExecutionAdmission(wire, Budget, Budget, default);
        NamedOnnxValue[] data = [Feed("t0", [1, 2, 3, 4]), Feed("t1", [-1, 2, -3, 4])];
        long required = admission.Verify(data, default);
        Assert.Equal(required, new ExecutionAdmission(wire, required, 32, default).Verify(data, default));
        Assert.Throws<InsufficientMemoryException>(() =>
            new ExecutionAdmission(wire, required - 1, 32, default).Verify(data, default));
        Assert.Throws<InsufficientMemoryException>(() =>
            new ExecutionAdmission(wire, required, 31, default).Verify(data, default));
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("dimension")]
    [InlineData("name")]
    [InlineData("source")]
    [InlineData("attribute")]
    [InlineData("flag")]
    [InlineData("domain")]
    [InlineData("cycle")]
    [InlineData("duplicate")]
    [InlineData("foreign")]
    public void OnlyTheCanonicalClosedProgramIsAccepted(string change)
    {
        var wire = RegionModel.CompileCpu(Arithmetic(RegionPhase.Inference), default);
        var model = ModelProto.Parser.ParseFrom(wire);
        var graph = model.Graph;
        switch (change)
        {
            case "unknown": graph.Node[0].OpType = "Other"; break;
            case "dimension": graph.Output[0].Type.TensorType.Shape.Dim[0].DimValue = 3; break;
            case "name": graph.Input[0].Name = "wrong"; break;
            case "source": graph.Node[0].Input[0] = "t-1"; break;
            case "attribute": graph.Node[0].Attribute.Add(graph.Node[0].Attribute[0].Clone()); break;
            case "flag": graph.Node[1].Attribute[0].Ints[3] = 2; break;
            case "domain": graph.Node[0].Domain = "custom"; break;
            case "cycle": graph.Node[0].Input[0] = "t2"; break;
            case "duplicate": graph.Output[1] = graph.Output[0].Clone(); break;
            case "foreign": model.ProducerName = "unexpected"; break;
            default: throw new InvalidOperationException();
        }
        var invalid = model.ToByteArray();
        Assert.Throws<InvalidDataException>(() => RegionModel.ReadCpu(model, invalid, Budget, default));
    }
}
