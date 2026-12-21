using System.Text;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Isolation;
using Microsoft.ML.OnnxRuntime;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class InferencePipeTests
{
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
            InferenceTensorsPipe.WriteResult(writer, new OnnxInferenceResult([tensor]), 1000);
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
        InferenceTensorsPipe.WriteResult(writer, new OnnxInferenceResult([tensor]) { Device = "cpu" }, 16);
        stream.Position = 0;
        Assert.Throws<InvalidDataException>(() => InferenceTensorsPipe.ReadResult(reader,
            new WorkerDevice(DeviceKind.Gpu, true, 0, 1, 0x1002), 16));
    }
}
