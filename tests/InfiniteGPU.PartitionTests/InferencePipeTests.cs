using System.Text;
using InfiniteGPU.Runtime;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Isolation;
using Microsoft.ML.OnnxRuntime;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class InferencePipeTests
{
    private static OnnxInferenceResult CpuResult(OnnxInferenceOutput tensor)
    {
        var trace = new InferenceTrace();
        trace.Begin(WorkerDevice.Cpu);
        trace.Executing();
        return trace.Finish(new OnnxInferenceResult([tensor]), false, 0, 0);
    }

    [Fact]
    public void AutomaticReceiptKeepsBothFailuresAndUsesHostTensorSizesAndProviderIds()
    {
        var request = new WorkerDevice(DeviceKind.Automatic, Index: 3, Provider: "OpenVINOExecutionProvider",
            Rates: new(1, 100, 50, 0x8086));
        var trace = new InferenceTrace(17);
        trace.Begin(new(DeviceKind.Gpu, true, 1));
        trace.Compiling();
        trace.Reject();
        trace.Begin(new(DeviceKind.Npu, true, Provider: "untrusted"));
        trace.Verifying();
        trace.Reject();
        trace.Begin(WorkerDevice.Cpu);
        trace.Executing();
        var output = InferenceTensors.Copy(Input("y", new[] { 1f, 2f }, 2), 16);
        var result = trace.Finish(new([output]), false, 999, 987);
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, true);
        InferenceTensorsPipe.WriteResult(writer, result, 16);
        Assert.DoesNotContain("untrusted", Encoding.UTF8.GetString(buffer.ToArray()));
        buffer.Position = 0;
        using var reader = new BinaryReader(buffer, Encoding.UTF8, true);
        var receipt = InferenceTensorsPipe.ReadResult(reader, request, 16, 12);
        Assert.Equal(3, receipt.Attempts.Count);
        Assert.Equal(new ExecutionTarget(Processor.Gpu, "DmlExecutionProvider", 3), receipt.Attempts[0].Planned);
        Assert.Equal(RegionOutcome.CompilationUnavailable, receipt.Attempts[0].Outcome);
        Assert.Equal("OpenVINOExecutionProvider", receipt.Attempts[1].Planned.Provider);
        Assert.Equal(RegionOutcome.PlacementNotVerified, receipt.Attempts[1].Outcome);
        Assert.Equal(RegionAttempt.Unknown, receipt.Attempts[1].Observed);
        var executed = receipt.Attempts[^1];
        Assert.Equal(Processor.Cpu, executed.Observed.Processor);
        Assert.Equal((12L, 8L), (executed.InputBytes, executed.OutputBytes));
        Assert.All(receipt.Attempts, step => Assert.Equal(17, step.StepCount));
        Assert.Equal(buffer.Length, buffer.Position);
    }

    [Fact]
    public void RejectsMismatchedIncompleteOrUnauthorizedEvidence()
    {
        var cpu = WorkerDevice.Cpu.Target(Processor.Cpu);
        var gpu = new ExecutionTarget(Processor.Gpu, "DmlExecutionProvider", 3);
        var unverified = RegionAttempt.Unknown;
        var automatic = new WorkerDevice(DeviceKind.Automatic, Index: 3, Rates: new(1, 100, 0));
        var required = new WorkerDevice(DeviceKind.Gpu, true, 3);
        var good = new RegionAttempt(0, 7, RegionPhase.Inference, gpu, gpu,
            RegionOutcome.Executed, 0, 0, TimeSpan.Zero, TimeSpan.FromTicks(1));
        var failed = good with { Observed = unverified, Outcome = RegionOutcome.CompilationUnavailable };
        var fallback = good with { Planned = cpu, Observed = cpu };
        Reject(required, DeviceKind.Gpu, good with { Observed = cpu });
        Reject(required, DeviceKind.Gpu, good with { Observed = unverified });
        Reject(required, DeviceKind.Gpu, good with { Compilation = TimeSpan.FromTicks(-1) });
        Reject(required, DeviceKind.Gpu, good with { Execution = TimeSpan.MaxValue });
        Reject(required, DeviceKind.Gpu, good with { StepCount = int.MaxValue });
        Reject(required, DeviceKind.Gpu, good with { Planned = unverified });
        Reject(required, DeviceKind.Gpu, failed);
        Reject(automatic, DeviceKind.Cpu, failed, failed, fallback);
        Reject(automatic, DeviceKind.Cpu, failed with { Outcome = (RegionOutcome)255 }, fallback);
        Reject(automatic, DeviceKind.Cpu, failed with { Planned = new(Processor.Npu, "unauthorized") }, fallback);
        Reject(automatic, DeviceKind.Cpu, good);
        Reject(automatic, DeviceKind.Cpu, good, fallback);
        Reject(automatic, DeviceKind.Gpu, fallback with { Observed = unverified, Outcome = RegionOutcome.MissingProvider }, good);

        static void Reject(WorkerDevice request, DeviceKind usage, params RegionAttempt[] attempts)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
            InferenceReceipt.Write(writer, attempts);
            stream.Position = 0;
            using var reader = new BinaryReader(stream, Encoding.UTF8, true);
            Assert.Throws<InvalidDataException>(() => InferenceReceipt.Read(reader, request, usage));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NpuReservationSurvivesStartupAndControlsCpuReceipts(bool required)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
        using var reader = new BinaryReader(stream, Encoding.UTF8, true);
        var device = new WorkerDevice(DeviceKind.Npu, required, Vendor: 0x8086, Hardware: 17,
            Provider: "OpenVINOExecutionProvider");
        InferenceProtocol.WriteStartup(writer, device, new InferenceBudget(1024, 256, 4096), [1, 2]);
        stream.Position = 0;
        var startup = InferenceProtocol.ReadStartup(reader, () => 4096);
        Assert.Equal(device, startup.Device);
        Assert.NotEqual(device with { Required = !required }, startup.Device);
        stream.SetLength(0);
        var tensor = InferenceTensors.Copy(Input("y", new[] { 1f }, 1), 16);
        InferenceTensorsPipe.WriteResult(writer, CpuResult(tensor), 16);
        stream.Position = 0;
        if (required)
            Assert.Throws<InvalidDataException>(() => InferenceTensorsPipe.ReadResult(reader, startup.Device, 16));
        else
            Assert.Equal("cpu", InferenceTensorsPipe.ReadResult(reader, startup.Device, 16).Device);
    }

    [Fact]
    public void FreshWorkerRequiresASeparateIsolationAcknowledgementBeforeLoadingAModel()
    {
        using var buffer = new MemoryStream([(byte)WorkerStatus.Ready, (byte)WorkerStatus.IsolationFailed,
            (byte)WorkerStatus.Isolated, (byte)WorkerStatus.Ready]);
        using var reader = new BinaryReader(buffer);
        Assert.Throws<InvalidDataException>(() => InferenceProtocol.Expect(reader, WorkerStatus.Isolated));
        Assert.Throws<InvalidOperationException>(() => InferenceProtocol.Expect(reader, WorkerStatus.Isolated));
        InferenceProtocol.Expect(reader, WorkerStatus.Isolated);
        InferenceProtocol.Expect(reader, WorkerStatus.Ready);
    }

    [Fact]
    public void EveryFixedWidthInputAndOutputKeepsItsExactBitPattern()
    {
        Verify(new[] { float.NaN, float.NegativeZero }, 2);
        Verify(new byte[] { 0, byte.MaxValue }, 1, 2);
        Verify(new sbyte[] { -127, 123 }, 2);
        Verify(new ushort[] { 65100 }, 1);
        Verify(new short[] { short.MinValue, short.MaxValue }, 2);
        Verify(Array.Empty<int>(), 1, 16, 0, 4);
        Verify(new[] { long.MinValue, long.MaxValue }, 1, 2);
        Verify(new[] { false, true }, 2);
        Verify(new[] { (Float16)0.03125f }, 1);
        Verify(new[] { double.Epsilon });
        Verify(new[] { uint.MaxValue }, 1);
        Verify(new[] { ulong.MaxValue, 0UL }, 2);
        Verify(new[] { (BFloat16)1.25f }, 1);

        static void Verify<T>(T[] data, params int[] shape) where T : unmanaged
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
            using var reader = new BinaryReader(stream, Encoding.UTF8, true);
            InferenceTensorsPipe.WriteInputs(writer, [Input("in", data, shape)], 1000);
            stream.Position = 0;
            Assert.Equal(InferenceProtocol.Execute, reader.ReadByte());
            var feed = Assert.Single(InferenceTensorsPipe.ReadInputs(reader, 1000));
            Assert.Equal("in", feed.Name);
            var expected = TensorCodec.Encode(data, shape, 1000);
            var tensor = InferenceTensors.Copy(feed, 1000);
            Assert.Equal(expected, TensorCodec.Encode(tensor.Data!, tensor.Dimensions!, 1000));
            stream.SetLength(0);
            InferenceTensorsPipe.WriteResult(writer, CpuResult(tensor), 1000);
            stream.Position = 0;
            var output = Assert.Single(InferenceTensorsPipe.ReadResult(reader, WorkerDevice.Cpu, 1000).Outputs);
            Assert.Equal(expected, TensorCodec.Encode(output.Data!, output.Dimensions!, 1000));
            Assert.Equal(tensor.ElementType, output.ElementType);
        }
    }

    [Fact]
    public void InvalidLengthRankAndCountAreRejectedBeforeAllocating()
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
        using var reader = new BinaryReader(stream, Encoding.UTF8, true);
        writer.Write(1);
        InferenceProtocol.WriteText(writer, "x");
        writer.Write(1);
        writer.Write(1);
        writer.Write(1048576);
        writer.Write(4 * 1048576);
        stream.Position = 0;
        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<InvalidDataException>(() => InferenceTensorsPipe.ReadInputs(reader, 1024));
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 1 << 20);
        stream.SetLength(0);
        writer.Write(1);
        InferenceProtocol.WriteText(writer, "x");
        writer.Write(1);
        writer.Write(int.MaxValue);
        stream.Position = 0;
        Assert.Throws<InvalidDataException>(() => InferenceTensorsPipe.ReadInputs(reader, 1024));
        stream.SetLength(0);
        writer.Write(int.MaxValue);
        stream.Position = 0;
        Assert.Throws<InvalidDataException>(() => InferenceTensorsPipe.ReadInputs(reader, 1024));
    }

    [Fact]
    public void QuotaIsCumulativeAndRejectsDuplicateNamesTruncationOrWrongDevice()
    {
        var item = Input("x", new float[] { 1, 2 }, 2);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
        using var reader = new BinaryReader(stream, Encoding.UTF8, true);
        InferenceTensorsPipe.WriteInputs(writer, [item, Input("other", new float[] { 3, 4 }, 2)], 16);
        stream.Position = 1;
        Assert.Throws<InvalidDataException>(() => InferenceTensorsPipe.ReadInputs(reader, 12));
        stream.Position = 1;
        stream.SetLength(stream.Length - 1);
        Assert.Throws<EndOfStreamException>(() => InferenceTensorsPipe.ReadInputs(reader, 16));
        stream.SetLength(0);
        InferenceTensorsPipe.WriteInputs(writer, [item, item], 16);
        stream.Position = 1;
        Assert.Throws<InvalidDataException>(() => InferenceTensorsPipe.ReadInputs(reader, 16));
        stream.SetLength(0);
        var tensor = InferenceTensors.Copy(item, 16);
        InferenceTensorsPipe.WriteResult(writer, CpuResult(tensor), 16);
        stream.Position = 0;
        Assert.Throws<InvalidDataException>(() => InferenceTensorsPipe.ReadResult(reader,
            new WorkerDevice(DeviceKind.Gpu, true, 0, 1, 0x1002), 16));
    }
}
