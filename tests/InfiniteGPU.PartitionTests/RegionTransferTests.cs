using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Desktop.Services.Isolation;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime.Admission;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class RegionTransferTests
{
    private const int Budget = 8 << 20;

    [Theory]
    [InlineData(RegionPhase.Inference)]
    [InlineData(RegionPhase.Forward)]
    [InlineData(RegionPhase.Backward)]
    public void DesktopRecompilesTheSameValidatedStepsAsThePortableWorker(RegionPhase phase)
    {
        var shape = new TensorSpec(ScalarType.Float32, [2, 2]);
        var region = new Region([shape, shape], [new(new TensorOperation(OperationKind.Sub), [0, 1]),
            new(new TensorOperation(OperationKind.Relu), [2])], [2, 3], Budget) { Phase = phase };
        var bytes = RegionModel.CompileProgram(region, default);
        var envelope = ModelProto.Parser.ParseFrom(bytes);
        Assert.True(RegionModel.HasProgram(envelope));
        var portable = RegionModel.ReadProgram(envelope, bytes, Budget, default);
        var admission = new ExecutionAdmission(bytes, Budget, Budget, default, prepareDirectMl: true, prepareNpu: true);
        admission.RequirePhase(phase);
        Assert.Throws<InvalidDataException>(() => admission.RequirePhase(
            phase == RegionPhase.Forward ? RegionPhase.Backward : RegionPhase.Forward));
        Assert.False(RegionModel.HasProgram(ModelProto.Parser.ParseFrom(admission.Executable)));
        Assert.True(RegionModel.Compile(portable, default).AsSpan().SequenceEqual(admission.Executable));

        float[] x = [1, 3, -4, -1], y = [4, 2, 2, -1];
        NamedOnnxValue[] data = [Input("t1", y, 2, 2), Input("t0", x, 2, 2)];
        admission.Verify(data, default);
        var trace = new InferenceTrace(admission.Steps);
        trace.Begin(WorkerDevice.Cpu with { Phase = phase });
        var result = admission.TryExecuteVectors(data, 1, trace, default);
        Assert.NotNull(result);
        admission.VerifyOutputs(result.Outputs);
        Assert.Equal([-3f, 1f, -6f, 0f], Assert.IsType<float[]>(result.Outputs[0].Data));
        Assert.Equal([0f, 1f, 0f, 0f], Assert.IsType<float[]>(result.Outputs[1].Data));
        using var options = new SessionOptions { InterOpNumThreads = 1, IntraOpNumThreads = 1 };
        using var session = new InferenceSession(admission.Executable, options);
        using var native = session.Run(data);
        Assert.Equal(native.SelectMany(v => v.AsTensor<float>()), result.Outputs.SelectMany(v => Assert.IsType<float[]>(v.Data)));
        Assert.Throws<InvalidDataException>(() => admission.Verify([Input("t0", x, 4), Input("t1", y, 2, 2)], default));
        envelope.Graph.Node[0].Input[0] = "t1";
        Assert.Throws<InvalidDataException>(() => new ExecutionAdmission(envelope.ToByteArray(), Budget, Budget, default));
    }

    [Fact]
    public void ByteAndBooleanKernelsUseTheSameManagedCpuTransport()
    {
        var region = new Region([new(ScalarType.Bool, [4])],
            [new(new TensorBitCast(ScalarType.UInt8), [0])], [1], Budget) { Phase = RegionPhase.Backward };
        var bytes = RegionModel.CompileProgram(region, default);
        var admission = new ExecutionAdmission(bytes, Budget, Budget, default);
        Assert.NotNull(admission.ManagedProgram);
        NamedOnnxValue[] data = [Input<bool>("t0", [true, false, false, true], 4)];
        Assert.Throws<InvalidDataException>(() => admission.ExecuteManaged(data, RegionPhase.Inference, default));
        var result = admission.ExecuteManaged(data, RegionPhase.Backward, default);
        Assert.Equal(new byte[] { 1, 0, 0, 1 }, Assert.IsType<byte[]>(Assert.Single(result.Outputs).Data));
        admission.VerifyOutputs(result.Outputs);
    }

    [Fact]
    public void DataDependentShapesRemainBoundedAfterRebuilding()
    {
        var region = new Region([new(ScalarType.Float32, [4])],
            [new(new DataSelection(OperationKind.NonZero), [0])], [1], Budget);
        byte[] bytes = RegionModel.CompileProgram(region, default);
        var admission = new ExecutionAdmission(bytes, Budget, Budget, default);
        using var options = new SessionOptions { InterOpNumThreads = 1, IntraOpNumThreads = 1 };
        using var session = new InferenceSession(admission.Executable, options);
        foreach (float[] input in new float[][] { [0, 2, 0, -3], [0, 0, 0, 0], [1, 1, 1, 1] })
        {
            NamedOnnxValue[] data = [Input("t0", input, 4)];
            admission.Verify(data, default);
            using var native = session.Run(data);
            var positions = Assert.Single(native).AsTensor<long>();
            var expected = Enumerable.Range(0, 4).Where(i => input[i] != 0).Select(i => (long)i).ToArray();
            Assert.Equal(expected, positions.ToArray());
            Assert.Equal([1, expected.Length], positions.Dimensions.ToArray());
        }
    }
}
