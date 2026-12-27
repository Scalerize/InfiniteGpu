using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Google.Protobuf;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using Microsoft.ML.OnnxRuntime.Tensors;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class ImageDecoderTests
{
    private static ModelProto Decoder()
    {
        var model = Model();
        model.OpsetImport[0].Version = 20;
        model.Graph.Input.Add(Tensor("encoded", 2, "bytes"));
        model.Graph.Input.Add(Tensor("other", 2, "length"));
        model.Graph.Node.Add(Op("ImageDecoder", ["encoded"], "pixels"));
        model.Graph.Node.Add(Op("Identity", ["other"], "unchanged"));
        model.Graph.Output.Add(Tensor("pixels", 2, "height", "width", 3));
        model.Graph.Output.Add(Tensor("unchanged", 2, "length"));
        return model;
    }

    private sealed class Storage(byte[] content) : HttpMessageHandler
    {
        internal int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Null(request.Headers.Authorization);
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) });
        }
    }

    [Theory]
    [InlineData("bmp")]
    [InlineData("png")]
    [InlineData("jpg")]
    [InlineData("jp2")]
    [InlineData("ppm")]
    [InlineData("tiff")]
    [InlineData("webp")]
    public async Task RawArtifactRequiresTheExactImagePort(string extension)
    {
        // The extension selects byte transport, never an implicit decoder or normalization.
        byte[] source = "P6\n# comment\n2 1\n255\nABCDEF"u8.ToArray();
        using var storage = new Storage(source);
        using var http = new HttpClient(storage) { BaseAddress = new Uri("https://api.example/") };
        var settings = new ExecutionSettings { MaxInputMiB = 1, TransferSeconds = 15, StorageHost = "data.example" };
        var parser = new InputParsingService(new ArtifactClient(http, settings), new TokenizerService(), settings);
        string digest = Convert.ToHexString(SHA256.HashData(source));
        string Parameters(string name, string hash) => JsonSerializer.Serialize(new
        {
            inference = new
            {
                bindings = new[] { new { tensorName = name, sha256 = hash, fileUrl = $"https://data.example/file.{extension}" } }
            }
        });
        var graph = Decoder().ToByteArray();
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            parser.BuildNamedInputsAsync(Parameters("other", digest), default, modelBytes: graph));
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            parser.BuildBatchAsync(Parameters("encoded", digest), 0, 2, null, graph, null, default));
        Assert.Equal(0, storage.Calls);
        var bytes = Assert.Single(await parser.BuildNamedInputsAsync(Parameters("encoded", digest), default, modelBytes: graph));
        var input = Assert.IsType<DenseTensor<byte>>(bytes.Value);
        Assert.Equal(new[] { source.Length }, input.Dimensions.ToArray());
        Assert.Equal(source, input.Buffer.ToArray());
        Assert.Equal(1, storage.Calls);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            parser.BuildNamedInputsAsync(Parameters("encoded", new string('0', 64)), default, modelBytes: graph));
        var fixedSize = Decoder();
        fixedSize.Graph.Input[0] = Tensor("encoded", 2, source.Length + 1);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            parser.BuildNamedInputsAsync(Parameters("encoded", digest), default, modelBytes: fixedSize.ToByteArray()));
    }

    [Fact]
    public void DimensionsAndCacheReflectTheCurrentStream()
    {
        var graph = Decoder().ToByteArray();
        var admission = new ExecutionAdmission(graph, 4 << 20, 1 << 20, default);
        long Peak(string size)
        {
            var stream = System.Text.Encoding.ASCII.GetBytes($"P6\n{size}\n255\n");
            return admission.Verify([Input("encoded", stream, stream.Length), Input("other", new byte[4], 4)], default);
        }
        var small = Peak("0001 0002");
        Assert.True(Peak("0100 0100") > small);
        Assert.Equal(small, Peak("0001 0002"));
        Assert.Throws<InsufficientMemoryException>(() => Peak("0400 0400"));
        Assert.Throws<InsufficientMemoryException>(() => Peak("9999 9999"));
        Assert.Equal(small, Peak("0001 0002"));
    }

    [Fact]
    public void RejectsUnprovenStreamsAndWrongDeclarations()
    {
        var graph = Decoder();
        graph.Graph.Initializer.Add(new TensorProto { Name = "encoded", DataType = 2, Dims = { 1 }, RawData = ByteString.CopyFrom(new byte[] { 1 }) });
        Assert.Throws<NotSupportedException>(() => ImageDecoderPlan.Create(graph, default));
        graph.Graph.Initializer.Clear();
        graph.Graph.Node[0].Domain = "custom";
        Assert.Null(ImageDecoderPlan.Create(graph, default));
        graph.Graph.Node[0].Domain = "";
        graph.Graph.Node[0].Attribute.Add(new AttributeProto { Name = "path", Type = AttributeProto.Types.AttributeType.String });
        Assert.Throws<NotSupportedException>(() => ImageDecoderPlan.Create(graph, default));
        graph.Graph.Node[0].Attribute.Clear();
        graph.Graph.Input[0].Type.TensorType.Shape.Dim.Add(new TensorShapeProto.Types.Dimension { DimValue = 1 });
        Assert.Throws<NotSupportedException>(() => ImageDecoderPlan.Create(graph, default));
    }

    [Fact]
    public void ChecksCodestreamDimensionsIndependentlyOfTheContainer()
    {
        byte[] encoded = new byte[45];
        BinaryPrimitives.WriteUInt32BigEndian(encoded, 0xff4fff51);
        BinaryPrimitives.WriteUInt16BigEndian(encoded.AsSpan(4), 41);
        void Set(int at, uint n) => BinaryPrimitives.WriteUInt32BigEndian(encoded.AsSpan(at), n);
        Set(8, 40); Set(12, 20); Set(24, 40); Set(28, 20);
        encoded[41] = 1; encoded[42] = 7; encoded[43] = 1; encoded[44] = 1;
        Assert.Equal(new RasterExtent(40, 20), ImageBounds.Encoded(encoded));
        Set(24, 1_000_000);
        Assert.Throws<InsufficientMemoryException>(() => ImageBounds.Encoded(encoded));
        Set(24, 1); Set(28, 1); Set(8, 1000);
        Assert.Throws<InsufficientMemoryException>(() => ImageBounds.Encoded(encoded));
        Set(24, 40); Set(28, 20); Set(8, 40);
        byte[] header = Convert.FromHexString("0000000C6A5020200D0A870A0000001E6A70326800000016696864720000001400000028000107070000000000006A703263");
        Assert.Equal(new RasterExtent(40, 20), ImageBounds.Encoded([.. header, .. encoded]));
        Set(8, 30);
        Assert.True(ImageBounds.Encoded([.. header, .. encoded]).Empty);
        encoded[41] = 30;
        Assert.True(ImageBounds.Encoded(encoded).Empty);
    }

    [Fact]
    public void MalformedFramesCannotTriggerAnImplicitCodec()
    {
        Assert.True(ImageBounds.Encoded("GIF89a"u8).Empty);
        Assert.True(ImageBounds.Encoded("P6\n-1 16\n255\n"u8).Empty);
        Assert.True(ImageBounds.Encoded("P6\n4294967296000 3\n255\n"u8).Empty);
        Assert.True(ImageBounds.Encoded("P5\n10 3\n0\n"u8).Empty);
        Assert.Equal(new RasterExtent(12, 5), ImageBounds.Encoded("P6\n12 # note\n5\n65535\n"u8));
        Assert.Throws<InsufficientMemoryException>(() => ImageBounds.Encoded("P4\n65535 1\n"u8));
    }
}
