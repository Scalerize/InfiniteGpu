using Google.Protobuf;
using InfiniteGPU.Desktop.Services.Isolation;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime.Admission;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class VectorProgramTests
{
    private const int Budget = 4 << 20;

    // Export an intermediate and consume it again. The initializer can be shared across calls
    // but no feed or public result can be used as temporary storage.
    private static ExecutionAdmission Admit(bool raw)
    {
        var model = Model("dynamic");
        var graph = model.Graph;
        graph.Input.Add(Tensor("x", 1, "n", 2));
        graph.Input.Add(Tensor("y", 1, "m", 2));
        var bias = new TensorProto { Name = "offset", DataType = 1, Dims = { 1 } };
        if (raw) bias.RawData = ByteString.CopyFrom(BitConverter.GetBytes(2f));
        else bias.FloatData.Add(2f);
        graph.Initializer.Add(bias);
        graph.Node.Add(Op("Sub", ["x", "y"], "difference"));
        graph.Node.Add(Op("Add", ["offset", "difference"], "sum"));
        graph.Node.Add(Op("Relu", ["sum"], "positive"));
        graph.Node.Add(Op("Neg", ["positive"], "answer"));
        graph.Output.Add(Tensor("answer", 1, "n", 2));
        graph.Output.Add(Tensor("difference", 1, "n", 2));
        return new(model.ToByteArray(), Budget, Budget, default, prepareDirectMl: true, prepareNpu: true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DataNamesShapesAndOutputOwnershipSurviveReuseAndRebinding(bool raw)
    {
        var admission = Admit(raw);
        float[] x = [1, 3, -4, -1], y = [4, 2, 2, -1];
        NamedOnnxValue[] data = [Input("y", y, 2, 2), Input("x", x, 2, 2)];
        var trace = new InferenceTrace(4);
        trace.Begin(WorkerDevice.Cpu);
        Assert.Null(admission.TryExecuteVectors(data, 1, trace, default));
        long peak = admission.Verify(data, default);
        var first = admission.TryExecuteVectors(data, 1, trace, default);
        Assert.NotNull(first);
        admission.VerifyOutputs(first.Outputs);
        Assert.Equal(peak, first.WorkingBytes);
        Assert.Equal(["answer", "difference"], first.Outputs.Select(x => x.Name));
        Assert.Equal([0f, -3f, 0f, -2f], Assert.IsType<float[]>(first.Outputs[0].Data));
        Assert.Equal([-3f, 1f, -6f, 0f], Assert.IsType<float[]>(first.Outputs[1].Data));
        Assert.Equal([1f, 3f, -4f, -1f], x);
        Assert.Equal([4f, 2f, 2f, -1f], y);
        var attempt = Assert.Single(first.Attempts);
        Assert.Equal(new ExecutionTarget(Processor.Cpu, "ManagedCpu"), attempt.Observed);
        Assert.Equal(attempt.Observed, attempt.Planned);
        Assert.Equal(32, attempt.InputBytes);
        Assert.Equal(32, attempt.OutputBytes);
        Assert.False(trace.CanRetryCompilation);

        // A shape hit re-borrows the new buffers in their current order.
        data = [Input("x", y, 2, 2), Input("y", x, 2, 2)];
        admission.Verify(data, default);
        trace = new InferenceTrace(admission.Steps);
        trace.Begin(WorkerDevice.Cpu);
        var second = admission.TryExecuteVectors(data, 2, trace, default);
        Assert.NotNull(second);
        Assert.Equal([-5f, -1f, -8f, -2f], Assert.IsType<float[]>(second.Outputs[0].Data));
        Assert.Equal([0f, -3f, 0f, -2f], Assert.IsType<float[]>(first.Outputs[0].Data));

        // Changing one feed to a row must also change the compiled strides.
        data = [Input("x", x, 2, 2), Input("y", new float[] { 1, 2 }, 1, 2)];
        admission.Verify(data, default);
        trace = new InferenceTrace(admission.Steps);
        trace.Begin(WorkerDevice.Cpu);
        var rows = admission.TryExecuteVectors(data, 1, trace, default);
        Assert.NotNull(rows);
        admission.VerifyOutputs(rows.Outputs);
        Assert.Equal([-2f, -3f, 0f, 0f], Assert.IsType<float[]>(rows.Outputs[0].Data));
        Assert.Equal([0f, 1f, -5f, -3f], Assert.IsType<float[]>(rows.Outputs[1].Data));

        data = [Input("x", new float[] { 1, 2 }, 1, 2), data[1]];
        admission.Verify(data, default);
        trace = new InferenceTrace(admission.Steps);
        trace.Begin(WorkerDevice.Cpu);
        Assert.Throws<OperationCanceledException>(() => admission.TryExecuteVectors(data, 1, trace, new(true)));
        var third = admission.TryExecuteVectors(data, 1, trace, default);
        Assert.NotNull(third);
        admission.VerifyOutputs(third.Outputs);
        Assert.Equal([-2f, -2f], Assert.IsType<float[]>(third.Outputs[0].Data));
        Assert.Equal([1, 2], Assert.IsType<int[]>(third.Outputs[0].Dimensions));
    }

    [Fact]
    public void OnlyTheCompletedCpuAttemptCanCarryManagedEvidence()
    {
        var admission = Admit(raw: true);
        NamedOnnxValue[] data = [Input("x", new float[] { 4, 8 }, 1, 2), Input("y", new float[] { 1, 2 }, 1, 2)];
        admission.Verify(data, default);
        var trace = new InferenceTrace(admission.Steps);
        var request = new WorkerDevice(DeviceKind.Automatic, Index: 3, Provider: "NPU", Rates: new(1, 1, 1));
        trace.Begin(new(DeviceKind.Npu, true, Provider: "NPU"));
        trace.Reject(RegionOutcome.CompilationUnavailable);
        trace.Begin(new(DeviceKind.Gpu, true, Index: 3));
        trace.Reject(RegionOutcome.PlacementNotVerified);
        trace.Begin(WorkerDevice.Cpu);
        var result = admission.TryExecuteVectors(data, 1, trace, default);
        Assert.NotNull(result);
        var attempts = result.Attempts;
        Assert.Equal(3, attempts.Count);
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        InferenceReceipt.Write(writer, attempts);
        buffer.Position = 0;
        using var reader = new BinaryReader(buffer);
        var read = InferenceReceipt.Read(reader, request, DeviceKind.Cpu);
        Assert.Equal(attempts.Select(a => a.Planned), read.Select(a => a.Planned));
        Assert.Equal(attempts.Select(a => a.Observed), read.Select(a => a.Observed));
        Assert.Equal("ManagedCpu", read[^1].Observed.Provider);
        buffer.Position = 0;
        Assert.Throws<InvalidDataException>(() =>
            InferenceReceipt.Read(reader, new WorkerDevice(DeviceKind.Gpu, true), DeviceKind.Cpu));
        Assert.Throws<InvalidDataException>(() => InferenceReceipt.Write(writer, [attempts[2], attempts[0]]));
    }
}
