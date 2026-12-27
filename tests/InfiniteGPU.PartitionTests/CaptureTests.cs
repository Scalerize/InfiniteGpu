using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Google.Protobuf;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Partitioning;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed partial class CaptureTests
{
    [Theory]
    [InlineData("", 1)]
    [InlineData("unknown/variant/", 2)]
    public async Task LocallyGeneratedGraphBindsByNameAndReadsOnlyStageData(string folder, int parts)
    {
        const int limit = 1 << 20;
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-Capture-");
        try
        {
            string remote = "unfamiliar-weights.safetensors";
            var origin = Directory.CreateDirectory(Path.Combine(root.FullName, folder));
            var model = AdmissionTests.Weighted();
            var reference = model.ToByteArray();
            await File.WriteAllTextAsync(Path.Combine(origin.FullName, "config.json"), """{"model_type":"unknown"}""");
            await WriteStateAsync(Path.Combine(origin.FullName, remote), model);
            using var hub = new HubClient(new RepositoryFixture(root.FullName));
            string id = (RepositoryFixture.Repository + "/" + folder).TrimEnd('/');
            var snapshot = await hub.SnapshotAsync(id, RepositoryFixture.Revision, limit, default);
            var shard = Assert.Single(snapshot.Shards);
            Assert.Equal(remote, shard.Remote);
            Assert.Equal("state-00000.safetensors", shard.Alias);
            Assert.Equal(8192L, shard.Bytes - shard.Header.Length - sizeof(long));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                hub.SnapshotAsync(id, snapshot.Revision, limit, default, new HubReadPolicy(MaxHeaderBytes: 10)));
            await Assert.ThrowsAsync<InvalidDataException>(() => hub.SnapshotAsync(id, snapshot.Revision, 1024, default));

            var original = model.ToByteArray();
            byte[] proof = Proof(model, original, snapshot);
            Assert.Throws<InvalidDataException>(() => OnnxCapture.Bind(snapshot with { Configuration = "{}"u8.ToArray() },
                original, proof, limit, default));
            var header = OnnxCapture.Bind(snapshot, original, proof, limit, default);
            var source = snapshot.BindGraph(header);
            Assert.True(source.Captured);
            Assert.StartsWith(folder + "capture-", source.File);
            Assert.True(HubGraph.IsCapture(source.File, source.Digest));
            using var stream = new MemoryStream(header);
            var package = await PinnedOnnxPackage.InspectAsync(hub, source, stream, limit, limit, default);
            Assert.NotNull(package);
            Assert.True(package.Captured);
            var index = await PinnedOnnxPackage.PrepareAsync(hub, package, header, default);
            var spec = new OnnxCompilationDto(limit, 16, package, limit);
            var feeds = new[] { Input("input", Enumerable.Range(1, 32).Select(n => (float)n).ToArray(), 1, 32) };
            var stages = Compiler.CompileSource(index.Graph, feeds, 0, null, parts, default, 1,
                [new(1 << 20, 1L << 30)], spec, index.Files).ToArray();
            Assert.Equal(parts, stages.Length);
            var expanded = new List<CompiledOnnxStage>();
            long bytes = 0;
            foreach (var stage in stages)
                expanded.Add(stage with { ModelBytes = await PinnedOnnxPackage.ExpandAsync(hub,
                    spec with { MaxStageModelBytes = stage.MaterializedBytes }, stage.ModelBytes, default, n => bytes += n) });
            Assert.Equal(8192L, bytes);
            Inference.Compare(reference, expanded, feeds);
            Assert.Throws<ArgumentException>(() => Compiler.CompileSource(index.Graph,
                [Input("input", new float[96], 3, 32)], 0, null, 0, default, 1,
                [new(1 << 20, 1L << 30)], spec, index.Files).ToArray());

            var changed = header.ToArray();
            changed[^1] ^= 1;
            await Assert.ThrowsAsync<InvalidDataException>(() => PinnedOnnxPackage.PrepareAsync(hub, package, changed, default));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                hub.OpenGraphRangesAsync(source, ["config.json"], limit, true, default));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                hub.OpenGraphRangesAsync(source with { Captured = false }, [remote], limit, true, default));
            Assert.Throws<InvalidDataException>(() => OnnxCapture.Bind(snapshot with { Revision = new string('b', 40) },
                original, proof, limit, default));
            model.Graph.Initializer[0].ExternalData[1].Value = "13";
            byte[] forged = model.ToByteArray();
            forged = OnnxCapture.Bind(snapshot, forged, Proof(model, forged, snapshot), limit, default);
            using var badStream = new MemoryStream(forged);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                PinnedOnnxPackage.InspectAsync(hub, snapshot.BindGraph(forged), badStream, limit, limit, default));
        }
        finally { root.Delete(true); }
    }

    private static async Task WriteStateAsync(string path, ModelProto model)
    {
        var shapes = model.Graph.Initializer.Select(t => new WeightSlice(t.Name, path, 0,
            t.RawData.Length, "F32", t.Dims.ToArray())).ToArray();
        await using var stream = File.Create(path);
        await stream.WriteAsync(HubClient.CompactHeader(shapes));
        foreach (var value in model.Graph.Initializer)
        {
            value.DataLocation = TensorProto.Types.DataLocation.External;
            value.ExternalData.Add(new StringStringEntryProto { Key = "location", Value = "state-00000.safetensors" });
            value.ExternalData.Add(new StringStringEntryProto { Key = "offset", Value = stream.Position.ToString(CultureInfo.InvariantCulture) });
            value.ExternalData.Add(new StringStringEntryProto { Key = "length", Value = "4096" });
            await stream.WriteAsync(value.RawData.Memory);
            value.RawData = ByteString.Empty;
        }
    }

    private static byte[] Proof(ModelProto model, byte[] bytes, CheckpointSnapshot snapshot)
    {
        static CapturePort Port(string name, string role) => new(name, role, "float32", [new("batch"), new(32)]);
        var data = new CaptureManifest(1, "onnx", "inference",
            new("transformers", snapshot.Fingerprint(), RepositoryFixture.Revision), [Port("input", "input")],
            [Port(model.Graph.Output.Single().Name, "output")], new() { ["batch"] = new(1, 2) },
            new("model.onnx", bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)), 17, 9));
        return JsonSerializer.SerializeToUtf8Bytes(data, JsonSerializerOptions.Web);
    }
}
