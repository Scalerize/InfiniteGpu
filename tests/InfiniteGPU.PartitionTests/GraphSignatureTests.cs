using System.Text.Json;
using Google.Protobuf;
using Onnx;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Partitioning;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class GraphSignatureTests
{
    [Fact]
    public void ReadsOnlyMetadataAndExcludesDenseAndSparseOverridableInitializers()
    {
        var model = Model();
        var graph = model.Graph;
        graph.Input.Add(Tensor("images/α", 1, "batch", 64));
        graph.Input.Add(Tensor("bias", 1, 64));
        graph.Input.Add(Tensor("sparse", 1, 64));
        graph.Initializer.Add(new TensorProto { Name = "bias", RawData = ByteString.CopyFrom(new byte[4 * 1024 * 1024]) });
        graph.SparseInitializer.Add(new SparseTensorProto { Values = new TensorProto { Name = "sparse" } });
        graph.Node.Add(Op("Add", ["images/α", "bias"], "result"));
        graph.Output.Add(Tensor("result", 1, "batch", 64));
        using var counting = new CountingStream(model.ToByteArray());
        var (inputs, outputs) = new OnnxSignatureReader(counting, default).Read();
        Assert.Equal(["images/α"], inputs);
        Assert.Equal(["result"], outputs);
        Assert.InRange(counting.BytesRead, 1, 1024);

        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, counting.ToArray());
            var reader = new OnnxParsingService();
            Assert.Equal(JsonSerializer.Serialize(reader.GetInputOutputNames(model)),
                JsonSerializer.Serialize(reader.GetInputOutputNames(path)));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("")]
    [InlineData("3A05")]
    [InlineData("3A025A04")]
    [InlineData("3A045A020A01")]
    [InlineData("3A02FFFF")]
    [InlineData("3A09000000000000000000")]
    [InlineData("3AFFFFFFFFFFFFFFFFFF02")]
    public void InvalidNestedLengthsAndVarintsFailClosed(string hex)
    {
        using var stream = new MemoryStream(Convert.FromHexString(hex));
        Assert.Throws<InvalidDataException>(() => new OnnxSignatureReader(stream, default).Read());
    }

    [Fact]
    public void RejectsExcessiveNamesAndHonoursCancellation()
    {
        var m = Model();
        m.Graph.Input.Add(Tensor(new string('x', 4097), 1, 1));
        using var input = new MemoryStream(m.ToByteArray());
        Assert.Throws<OperationCanceledException>(() => new OnnxSignatureReader(input, new CancellationToken(true)).Read());
        Assert.Throws<InvalidDataException>(() => new OnnxSignatureReader(input, default).Read());
    }

    private sealed class CountingStream(byte[] data) : MemoryStream(data)
    {
        public long BytesRead { get; private set; }

        public override int ReadByte()
        {
            BytesRead++;
            return base.ReadByte();
        }

        public override int Read(Span<byte> buffer)
        {
            int read = base.Read(buffer);
            BytesRead += read;
            return read;
        }
    }
}
