using System.Globalization;
using Google.Protobuf;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Partitioning;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class HubGraphTests
{
    [Theory]
    [InlineData("weights/data.bin")]
    [InlineData("arbitrary-name.safetensors")]
    [InlineData(null)]
    public async Task JoinsExternalTensorDataAndPreservesSplitOutput(string? location)
    {
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-OnnxBinding-");
        try
        {
            var root = temp.CreateSubdirectory("hub");
            var staging = temp.CreateSubdirectory("local");
            var reference = AdmissionTests.Weighted();
            var model = reference.Clone();
            var values = model.Graph.Initializer;
            string name = location ?? "model.safetensors";
            var file = Path.Combine(root.FullName, name);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            bool archive = name.EndsWith(".safetensors", StringComparison.Ordinal);
            await using (var stream = File.Create(file))
            {
                if (archive)
                {
                    var shapes = values.Reverse().Select(t => new WeightSlice(t.Name, name, 0,
                        t.RawData.Length, "F32", t.Dims.ToArray())).ToArray();
                    await stream.WriteAsync(HubClient.CompactHeader(shapes));
                }
                else await stream.WriteAsync(new byte[127]);
                foreach (var value in values.Reverse())
                {
                    if (location != null) External(value, name, archive ? null : stream.Position);
                    await stream.WriteAsync(value.RawData.Memory);
                    value.RawData = ByteString.Empty;
                }
            }

            await File.WriteAllBytesAsync(Path.Combine(root.FullName, "custom.onnx"), model.ToByteArray());
            using var hub = new HubClient(new RepositoryFixture(root.FullName));
            string source = Path.Combine(staging.FullName, "graph");
            var graph = await hub.DownloadGraphAsync(RepositoryFixture.Repository, RepositoryFixture.Revision,
                null, source, 1 << 20, default);
            var result = await OnnxPackage.PrepareAsync(hub, graph, source, staging.FullName, 1 << 20, default);
            byte[] merged = await File.ReadAllBytesAsync(result.Path);
            Assert.Equal(merged.Length, result.Bytes);
            Assert.Equal(reference, ModelProto.Parser.ParseFrom(merged));
            var feeds = new[] { Input("input", Enumerable.Range(1, 32).Select(n => (float)n).ToArray(), 1, 32) };
            var stages = Compiler.Compile(merged, feeds, 9700);
            Assert.Equal(2, stages.Count);
            Inference.Compare(reference.ToByteArray(), stages, feeds);
            if (location != null)
            {
                var header = model.ToByteArray();
                using var inspect = new MemoryStream(header);
                var package = await PinnedOnnxPackage.InspectAsync(hub, graph, inspect, 2048, 1 << 20, default);
                Assert.NotNull(package);
                var index = await PinnedOnnxPackage.PrepareAsync(hub, package, header, default);
                var limits = new OnnxCompilationDto(2200, 12, package, 1 << 20);
                var compact = Compiler.CompileSource(index.Graph, feeds, 7300, null, 0,
                    default, 1, null, limits, index.Files).ToArray();
                Assert.True(compact.Length >= 4);
                Assert.True(compact.Sum(s => s.ModelBytes.Length) < 4096);
                var materialized = new List<CompiledOnnxStage>();
                foreach (var stage in compact)
                {
                    var spec = limits with { MaxStageModelBytes = stage.MaterializedBytes };
                    var bytes = await PinnedOnnxPackage.ExpandAsync(hub, spec, stage.ModelBytes, default);
                    Assert.Equal(stage.MaterializedBytes, bytes.LongLength);
                    materialized.Add(stage with { ModelBytes = bytes });
                }
                Inference.Compare(reference.ToByteArray(), materialized, feeds);
            }
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public async Task NestedSubgraphsAndSparseIndicesAreAlsoMaterialized()
    {
        string file = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(file, new byte[4096]);
            var external = new TensorProto { Name = "x", DataType = 1, Dims = { 1024 } };
            External(external, "raw", 0);
            var node = new NodeProto { OpType = "If" };
            node.Attribute.Add(new AttributeProto { G = new GraphProto { Initializer = { external } } });
            var model = Model();
            model.Graph.Node.Add(node);
            model.Graph.SparseInitializer.Add(new SparseTensorProto { Indices = external.Clone() });
            using var input = new MemoryStream(model.ToByteArray());
            var plan = new OnnxSignatureReader(input, default).ReadPackage(16384, 4096);
            using var output = new MemoryStream();
            await plan.WriteAsync(input, output, [new GraphWeightFile("raw", file, 4096, null)], default);
            var graph = ModelProto.Parser.ParseFrom(output.ToArray()).Graph;
            Assert.Equal(4096, graph.Node[0].Attribute[0].G.Initializer[0].RawData.Length);
            Assert.Equal(4096, graph.SparseInitializer[0].Indices.RawData.Length);
        }
        finally { File.Delete(file); }
    }

    [Theory]
    [InlineData("../out")]
    [InlineData("a/../b")]
    [InlineData("/absolute")]
    [InlineData("https://example.invalid/x")]
    [InlineData("C:\\private")]
    [InlineData("%2e%2e/secrets")]
    public void InvalidLocationsNeverBecomeLocalFiles(string location)
    {
        var model = AdmissionTests.Weighted();
        var value = model.Graph.Initializer[0];
        value.RawData = ByteString.Empty;
        External(value, location, 0);
        using var source = new MemoryStream(model.ToByteArray());
        Assert.Throws<InvalidDataException>(() => new OnnxSignatureReader(source, default).ReadPackage(16384, 4096));
    }

    [Theory]
    [InlineData("F16", 32, 32)]
    [InlineData("F32", 16, 64)]
    public void RejectsMismatchedSafeTensorTypeAndShape(string dataType, int rows, int columns)
    {
        var value = AdmissionTests.Weighted().Graph.Initializer[0];
        value.RawData = ByteString.Empty;
        var tensor = OnnxExternalTensor.Read(value, false);
        var weights = new Dictionary<string, WeightSlice>
        {
            [value.Name] = new(value.Name, "", 8, 4096, dataType, [rows, columns])
        };
        Assert.Throws<InvalidDataException>(() => tensor.Resolve(new Dictionary<string, GraphWeightFile>(), weights));
    }

    [Fact]
    public void EnforcesFinalGraphBudgetAndLeavesEmbeddedWeightsAlone()
    {
        var model = AdmissionTests.Weighted();
        using var original = new MemoryStream(model.ToByteArray());
        var inline = new OnnxSignatureReader(original, default).ReadPackage(16384, 128);
        Assert.Empty(inline.Edits);
        foreach (var value in model.Graph.Initializer) value.RawData = ByteString.Empty;
        using var graph = new MemoryStream(model.ToByteArray());
        Assert.Throws<InvalidDataException>(() => new OnnxSignatureReader(graph, default).ReadPackage(5000, 4096));
    }

    private static void External(TensorProto tensor, string file, long? offset)
    {
        tensor.DataLocation = TensorProto.Types.DataLocation.External;
        tensor.ExternalData.Add(new StringStringEntryProto { Key = "location", Value = file });
        if (offset.HasValue)
            tensor.ExternalData.Add(new StringStringEntryProto { Key = "offset", Value = offset.Value.ToString(CultureInfo.InvariantCulture) });
        tensor.ExternalData.Add(new StringStringEntryProto { Key = "length", Value = "4096" });
    }
}
