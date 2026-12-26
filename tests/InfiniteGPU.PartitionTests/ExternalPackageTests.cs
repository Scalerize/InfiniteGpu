using Google.Protobuf;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using InfiniteGPU.Desktop.Services;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class ExternalPackageTests
{
    private const string Key = "weights/chunk.bin";
    private static NamedOnnxValue[] Feeds => [Input("input", Enumerable.Range(1, 32).Select(n => (float)n).ToArray(), 1, 32)];

    [Fact]
    public void ReadsOnlyTheCurrentStageAndRestoresStreamPosition()
    {
        using var package = new TrackedStream();
        var model = External(package);
        var streams = new Dictionary<string, Stream> { [Key] = package };
        using var stages = Compiler.CompilePackageStages(model.ToByteArray(), Feeds, 9700, streams).GetEnumerator();
        Assert.Equal(0, package.BytesRead);
        var parts = new List<CompiledOnnxStage>();
        for (int i = 1; i <= 2; i++)
        {
            Assert.True(stages.MoveNext());
            parts.Add(stages.Current);
            Assert.Equal(4096 * i, package.BytesRead);
            Assert.Equal(17, package.Position);
            var weight = Parser.Deserialize(stages.Current.ModelBytes).Graph.Initializer.Single();
            Assert.Equal(TensorProto.Types.DataLocation.Default, weight.DataLocation);
            Assert.Empty(weight.ExternalData);
            Assert.Equal(4096, weight.RawData.Length);
        }
        Assert.False(stages.MoveNext());
        Inference.Compare(AdmissionTests.Weighted().ToByteArray(), parts, Feeds);
    }

    [Fact]
    public void UnaffordableWeightsAreRejectedWithoutReadingThePackage()
    {
        using var package = new TrackedStream();
        var model = External(package).ToByteArray();
        Assert.Throws<NotSupportedException>(() => Compiler.Compile(model, Feeds, 9700));
        Assert.Throws<InvalidOperationException>(() => Compiler.CompilePackageStages(model, Feeds, 256,
            new Dictionary<string, Stream> { [Key] = package }).ToArray());
        Assert.Equal(0, package.BytesRead);
    }

    [Fact]
    public void ReadsOnlySelectedColumnsBeforeTheNextStage()
    {
        using var package = new TrackedStream();
        var model = External(package);
        using var iterator = Compiler.CompilePackageStages(model.ToByteArray(), Feeds, 8192,
            new Dictionary<string, Stream> { [Key] = package }).GetEnumerator();
        var stages = new List<CompiledOnnxStage>();
        long serialized = 0;
        while (iterator.MoveNext())
        {
            var stage = iterator.Current;
            stages.Add(stage);
            foreach (var weight in Parser.Deserialize(stage.ModelBytes).Graph.Initializer)
            {
                Assert.InRange(weight.RawData.Length, 1, 4095);
                serialized += weight.RawData.Length;
            }
            Assert.Equal(serialized, package.BytesRead);
            Assert.Equal(17, package.Position);
        }
        Assert.Equal(8192, serialized);
        Inference.Compare(AdmissionTests.Weighted().ToByteArray(), stages, Feeds);
    }

    [Theory]
    [InlineData("../out.bin", "64", "4096")]
    [InlineData("/absolute.bin", "64", "4096")]
    [InlineData("C:/absolute.bin", "64", "4096")]
    [InlineData("https://invalid.example", "64", "4096")]
    [InlineData("weights/chunk.bin", "-1", "4096")]
    [InlineData("weights/chunk.bin", "9223372036854775807", "4096")]
    [InlineData("weights/chunk.bin", "64", "8192")]
    public void InvalidLocationsAndSlicesAreRejectedEvenIfOffered(string location, string offset, string length)
    {
        using var package = new TrackedStream();
        var model = External(package);
        var metadata = model.Graph.Initializer[0].ExternalData;
        metadata[0].Value = location;
        metadata[1].Value = offset;
        metadata[2].Value = length;
        var streams = new Dictionary<string, Stream> { [Key] = package, [location] = package };
        Assert.Throws<InvalidDataException>(() =>
            Compiler.CompilePackageStages(model.ToByteArray(), Feeds, 9700, streams).ToArray());
        Assert.Equal(0, package.BytesRead);
    }

    [Fact]
    public void CancellationBetweenStagesStopsFurtherReads()
    {
        using var package = new TrackedStream();
        var model = External(package).ToByteArray();
        var streams = new Dictionary<string, Stream> { [Key] = package };
        using var timer = new CancellationTokenSource();
        using var stages = Compiler.CompilePackageStages(model, Feeds, 9700, streams, cancellationToken: timer.Token).GetEnumerator();
        Assert.True(stages.MoveNext());
        timer.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => stages.MoveNext());
        Assert.Equal(4096, package.BytesRead);
        Assert.Equal(17, package.Position);
    }

    private static ModelProto External(Stream stream)
    {
        var model = AdmissionTests.Weighted();
        stream.Write(new byte[64]);
        foreach (var weight in model.Graph.Initializer)
        {
            var offset = stream.Position;
            stream.Write(weight.RawData.Span);
            weight.RawData = ByteString.Empty;
            weight.DataLocation = TensorProto.Types.DataLocation.External;
            weight.ExternalData.Add(new StringStringEntryProto { Key = "location", Value = Key });
            weight.ExternalData.Add(new StringStringEntryProto { Key = "offset", Value = offset.ToString(System.Globalization.CultureInfo.InvariantCulture) });
            weight.ExternalData.Add(new StringStringEntryProto { Key = "length", Value = "4096" });
        }
        stream.Position = 17;
        return model;
    }

    private sealed class TrackedStream : MemoryStream
    {
        public long BytesRead { get; private set; }

        public override int Read(Span<byte> buffer)
        {
            int amount = base.Read(buffer[..Math.Min(buffer.Length, 333)]);
            BytesRead += amount;
            return amount;
        }
    }
}
