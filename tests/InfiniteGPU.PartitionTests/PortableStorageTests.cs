using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using Xunit;
using Xunit.Abstractions;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

/// <summary>One approved module saved in multiple encodings, two physical ORT stages.</summary>
public sealed class PortableStorageTests(ITestOutputHelper log)
{
    private const int Limit = 1 << 20;
    private const string Repository = "unfamiliar/independent";

    [BridgeParityTests.BridgeTheory]
    [InlineData("safetensors", "state.safetensors")]
    [InlineData("zip", "pytorch_model.bin")]
    [InlineData("legacy", "pytorch_model.bin")]
    [InlineData("shards", "pytorch_model.bin.index.json")]
    [InlineData("flax", "flax_model.msgpack")]
    [InlineData("flax-chunked", "flax_model.msgpack")]
    [InlineData("keras", "tf_model.h5")]
    [InlineData("gguf", "model.gguf")]
    public Task PartitionFromRealDirectory(string sample, string selection) => CompareAsync(sample, selection, false);

    [BridgeParityTests.BridgeTheory]
    [InlineData("gguf", "model.gguf")]
    [InlineData("safetensors", "state.safetensors")]
    public Task PartitionQuantizedReference(string sample, string selection) => CompareAsync(sample, selection, true);

    private async Task CompareAsync(string sample, string selection, bool quantized)
    {
        string root = Path.Combine(Environment.GetEnvironmentVariable("INFINITEGPU_BRIDGE_FIXTURES")!,
            quantized ? "gguf-q4-0" : "multiformat");
        string source = Path.Combine(root, "reference", sample);
        using var identity = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, "identity.json")));
        string revision = identity.RootElement.GetProperty("revision").GetString()!;
        using var hub = new HubClient(new RepositoryFixture(new RepositoryFixture.Snapshot(Repository, revision, source)));
        var local = new[] { "model.py", "request.json" }.Select(f => Path.Combine(root, f)).ToArray();
        var module = await LocalModuleBundle.ReadAsync(local, false, (p, _, ct) => File.ReadAllBytesAsync(p, ct), default);
        Assert.Equal(identity.RootElement.GetProperty("trust").GetString(), module.SourceSha256);
        var snapshot = await hub.SnapshotForModuleAsync(Repository, revision, selection, module.SourceBytes, Limit, default);
        long total = Directory.GetFiles(source).Where(p => !p.EndsWith(".json", StringComparison.Ordinal))
            .Sum(p => new FileInfo(p).Length);
        Assert.Equal(total, snapshot.Shards.Sum(s => s.SourceBytes));
        Assert.Equal(sample == "shards" ? 2 : 1, snapshot.Shards.Count);
        long values = quantized ? 256L * 256 + 256 + 16 * 256 + 16 : 145L;
        Assert.Equal(values * sizeof(float), snapshot.Shards.Sum(s => s.Bytes - 8 - s.Header.Length));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            hub.SnapshotForModuleAsync(Repository, revision, selection, module.SourceBytes, total - 1, default));
        await VerifyMaterializedAsync(hub, snapshot, identity.RootElement.GetProperty("tensors"));
        await VerifySelectedAsync(hub, snapshot, identity.RootElement.GetProperty("tensors"), quantized);
        var staged = module.WithExternalState(snapshot);
        var directory = Path.Combine(root, "exports", sample);
        if (Environment.GetEnvironmentVariable("INFINITEGPU_STAGE_STORAGE") == "1")
        {
            Stage(staged, snapshot, directory);
            return;
        }

        string path = Path.Combine(directory, "out");
        var graph = await File.ReadAllBytesAsync(Path.Combine(path, "model.onnx"));
        var proof = await File.ReadAllBytesAsync(Path.Combine(path, "manifest.json"));
        var bound = LocalModuleGraph.Bind(staged, snapshot, graph, proof, Limit, default);
        var remote = snapshot.BindGraph(bound);
        using var stream = new MemoryStream(bound);
        var package = await PinnedOnnxPackage.InspectAsync(hub, remote, stream, Limit, Limit, default);
        Assert.NotNull(package);
        Assert.Equal(Math.Max(total, values * sizeof(float)), package.WeightBytes);
        var index = await PinnedOnnxPackage.PrepareAsync(hub, package, bound, default);
        var spec = new OnnxCompilationDto(Limit, 16, package, Limit);
        var inputs = new[] { NumpyTensor.DecodeOwned("x", await File.ReadAllBytesAsync(Path.Combine(root, "x.npy"))) };
        var stages = Compiler.CompileSource(index.Graph, inputs, 0, null, 2, default, 1,
            [new(1 << 20, 1L << 30)], spec, index.Files).ToArray();
        Assert.Equal(2, stages.Length);
        var expanded = new List<CompiledOnnxStage>();
        long transferred = 0;
        foreach (var stage in stages)
        {
            var bytes = await PinnedOnnxPackage.ExpandAsync(hub,
                spec with { MaxStageModelBytes = stage.MaterializedBytes }, stage.ModelBytes, default, n => transferred += n);
            expanded.Add(stage with { ModelBytes = bytes });
        }
        // The compiler reads both bias vectors (at most 256 floats). The stages
        // fetch the two matrices once in their source encoding.
        if (quantized)
        {
            long matrices = (values - 272) * (sample == "gguf" ? 18 : 128) / 32;
            Assert.Equal(matrices, transferred);
        }
        else Assert.Equal(135L * sizeof(float), transferred);
        byte[] full = await InlineAsync(hub, remote, bound);
        var actual = Inference.Compare(full, expanded, inputs)["scores"].AsTensor<float>();
        var expected = NumpyTensor.DecodeOwned("scores",
            await File.ReadAllBytesAsync(Path.Combine(root, "expected", "scores.npy"))).AsTensor<float>();
        Assert.Equal(expected.Dimensions.ToArray(), actual.Dimensions.ToArray());
        float error = actual.Zip(expected, (x, y) => MathF.Abs(x - y)).Max();
        log.WriteLine($"{sample} · {transferred} bytes · max abs error {error:E4}");
        Assert.InRange(error, 0, 1e-5f);
        if (sample == "flax-chunked") await CheckStripesAsync(hub, remote, Assert.Single(snapshot.Shards));
    }

    private static void Stage(LocalModuleBundle staged, CheckpointSnapshot snapshot, string directory)
    {
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-Aliases-");
        try
        {
            staged.Stage(temp.FullName, default);
            SnapshotShard.WriteHeaders(temp.FullName, snapshot.Shards, default);
            foreach (var file in snapshot.Shards)
                Assert.Equal(file.Header.LongLength + 8, new FileInfo(Path.Combine(temp.FullName, file.Alias)).Length);
            Directory.CreateDirectory(directory);
            foreach (var file in temp.EnumerateFiles())
            {
                string path = Path.Combine(directory, file.Name);
                if (!File.Exists(path)) file.CopyTo(path);
                else Assert.Equal(File.ReadAllBytes(file.FullName), File.ReadAllBytes(path));
            }
        }
        finally { temp.Delete(true); }
    }

    private static async Task VerifyMaterializedAsync(HubClient hub, CheckpointSnapshot state, JsonElement oracle)
    {
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            hub.ReadTrainingWeightsAsync(state, state.Shards.Sum(s => s.Bytes) - 1, default));
        var files = await hub.ReadTrainingWeightsAsync(state, Limit, default);
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, data) in files.Where(p => p.Key.EndsWith(".safetensors", StringComparison.Ordinal)))
        {
            int header = checked((int)BinaryPrimitives.ReadInt64LittleEndian(data));
            using var json = JsonDocument.Parse(data.AsMemory(8, header));
            foreach (var entry in json.RootElement.EnumerateObject())
            {
                if (entry.Name == "__metadata__") continue;
                var truth = oracle.GetProperty(entry.Name);
                Assert.Equal(truth.GetProperty("shape").EnumerateArray().Select(i => i.GetInt32()),
                    entry.Value.GetProperty("shape").EnumerateArray().Select(i => i.GetInt32()));
                var range = entry.Value.GetProperty("data_offsets");
                int start = range[0].GetInt32(), length = range[1].GetInt32() - start;
                var hash = SHA256.HashData(data.AsSpan(header + 8 + start, length));
                Assert.Equal(truth.GetProperty("sha256").GetString(), Convert.ToHexStringLower(hash));
                keys.Add(entry.Name, name);
            }
        }
        Assert.Equal(4, keys.Count);
        if (state.Shards.Count == 1) return;
        using var index = JsonDocument.Parse(files["model.safetensors.index.json"]);
        var map = index.RootElement.GetProperty("weight_map");
        foreach (var pair in keys) Assert.Equal(pair.Value, map.GetProperty(pair.Key).GetString());
    }

    // Reuse the same verified directories as an offline library source. The projection
    // and a convolution are deliberately requested in a different order than storage.
    private static async Task VerifySelectedAsync(HubClient hub, CheckpointSnapshot snapshot, JsonElement oracle,
        bool quantized)
    {
        var state = snapshot with { Library = "transformers", Configuration = "{}"u8.ToArray(), MetadataFiles = null };
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in state.Shards)
        {
            using var header = JsonDocument.Parse(file.Header);
            foreach (var item in header.RootElement.EnumerateObject())
                if (item.Name != "__metadata__") aliases.Add(item.Name, file.Alias);
        }
        TrainableParameter Parameter(string name) => new("network." + name, aliases[name], name);
        var selected = new TrainingSelection(1, state.Fingerprint(),
            [Parameter("dense.bias"), Parameter(quantized ? "output.weight" : "conv.weight")]);
        byte[] fileBytes = await hub.ReadTrainableAsync(state, selected, Limit, default);
        var frozen = new FrozenTraining(1, "explicit", selected.Parameters, Convert.ToHexStringLower(SHA256.HashData(fileBytes)),
            [], "float32");
        var values = frozen.InitialValues(fileBytes);
        Assert.Equal(2, values.Count);
        foreach (var item in selected.Parameters)
            Assert.Equal(oracle.GetProperty(item.Name).GetProperty("sha256").GetString(),
                Convert.ToHexStringLower(SHA256.HashData(values[item.Parameter].Bytes.Span)));
        Assert.Equal((quantized ? 256 + 16 * 256 : 5 + 120) * 4, values.Sum(p => p.Value.Bytes.Length));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            hub.ReadTrainableAsync(state, selected, fileBytes.Length - 1, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => hub.ReadTrainableAsync(state,
            selected with { SourceSha256 = new string('8', 64) }, Limit, default));
        foreach (var invalid in new[]
        {
            selected.Parameters[0] with { File = "../outside" }, selected.Parameters[0] with { Name = "missing" },
            selected.Parameters[0] with { Parameter = "__metadata__" }
        })
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                hub.ReadTrainableAsync(state, selected with { Parameters = [invalid] }, Limit, default));
        var duplicate = selected.Parameters[0] with { Parameter = "alias" };
        await Assert.ThrowsAsync<InvalidDataException>(() => hub.ReadTrainableAsync(state,
            selected with { Parameters = [selected.Parameters[0], duplicate] }, Limit, default));
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            hub.ReadTrainableAsync(state, selected, Limit, cancel.Token));
        fileBytes[^1] ^= 1;
        Assert.Throws<InvalidDataException>(() => frozen.InitialValues(fileBytes));
    }

    private static async Task<byte[]> InlineAsync(HubClient hub, HubGraph remote, byte[] graph)
    {
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-Storage-");
        try
        {
            string path = Path.Combine(temp.FullName, "input.onnx");
            await File.WriteAllBytesAsync(path, graph);
            var merged = await OnnxPackage.PrepareAsync(hub, remote, path, temp.FullName, Limit, default);
            return await File.ReadAllBytesAsync(merged.Path);
        }
        finally { temp.Delete(true); }
    }

    private static async Task CheckStripesAsync(HubClient hub, HubGraph graph, SnapshotShard shard)
    {
        var weight = shard.Storage!.Resolve("conv.weight").Tensor;
        var ranges = await hub.OpenGraphRangesAsync(graph, [shard.Remote], Limit, false, default);
        byte[] dense = new byte[weight.Length], stripes = new byte[60];
        GraphRange Range(long start, int stride, int run, byte[] bytes) =>
            new(shard.Remote, weight.Offset + start, stride, run, bytes);
        await ranges.ReadAsync([Range(0, dense.Length, dense.Length, dense)], Limit, default);
        await ranges.ReadAsync([Range(19, 40, 12, stripes)], Limit, default);
        for (int i = 0; i < 5; i++)
            Assert.True(dense.AsSpan(19 + 40 * i, 12).SequenceEqual(stripes.AsSpan(12 * i, 12)));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ranges.ReadAsync([Range(weight.Length - 8, 12, 12, new byte[12])], Limit, default));
    }
}
