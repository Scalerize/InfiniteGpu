using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class LocalModuleTests
{
    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static byte[] ArrayFile(string type = "<f4", string extra = "", string order = "False")
    {
        string header = $"{{'descr': '{type}', 'fortran_order': {order}, 'shape': (2, 1), {extra}}}";
        header = header.PadRight(117) + "\n";
        return [0x93, .. "NUMPY"u8, 1, 0, (byte)header.Length, 0, .. Encoding.ASCII.GetBytes(header),
            .. BitConverter.GetBytes(2.5f), .. BitConverter.GetBytes(-1f)];
    }

    private static Dictionary<string, byte[]> Files(string input = "x.npy") => new()
    {
        ["request.json"] = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1, source = new { kind = "module", path = "model.py" },
            inputs = new[] { new { name = "x", shape = new object[] { "batch", 1 }, dtype = "float32", file = input } },
            outputs = new[] { "prediction" },
            dimensions = new { batch = new { min = 1, max = 4 } }
        }),
        ["model.py"] = "def build():\n    return Custom()\n"u8.ToArray(),
        ["x.npy"] = ArrayFile()
    };

    private static Task<LocalModuleBundle> Select(Dictionary<string, byte[]> files, bool run = false) =>
        LocalModuleBundle.ReadAsync(files.Keys.ToArray(), run, (file, _, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(files[file].ToArray());
        }, default);

    [Fact]
    public async Task ConsentPinsAnImmutableSetOfExplicitlySelectedFiles()
    {
        var files = Files();
        var bundle = await Select(files);
        Assert.Equal(Digest(files["model.py"]), bundle.SourceSha256);
        Assert.Equal(Digest(files["request.json"]), bundle.RequestSha256);
        foreach (var bytes in files.Values) bytes[0] ^= 1;
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-Code-");
        try
        {
            bundle.Stage(root.FullName, default);
            foreach (var file in bundle.Files)
                Assert.Equal(file.Sha256, Digest(await File.ReadAllBytesAsync(Path.Combine(root.FullName, file.Name))));
            Assert.Throws<IOException>(() => bundle.Stage(root.FullName, default));
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData("../x.npy")]
    [InlineData("data/x.npy")]
    [InlineData(@"data\x.npy")]
    [InlineData("x.npy:alternate")]
    [InlineData("other.npy")]
    public async Task NeverDiscoverFilesFromRequestPaths(string file) =>
        await Assert.ThrowsAsync<InvalidDataException>(() => Select(Files(file)));

    [Fact]
    public async Task RejectHiddenCodeUnrequestedFilesAndPickleMetadata()
    {
        var files = Files();
        files["model.py"] = Encoding.UTF8.GetBytes("print(1) #\u202e");
        await Assert.ThrowsAsync<InvalidDataException>(() => Select(files));
        files = Files();
        files["extra.py"] = [42];
        await Assert.ThrowsAsync<InvalidDataException>(() => Select(files));
        files = Files();
        files["x.npy"] = ArrayFile("|O");
        await Assert.ThrowsAsync<InvalidDataException>(() => Select(files));
        Assert.Throws<InvalidDataException>(() => LocalArray.Read(ArrayFile(extra: "'descr': '|O',"), "float32"));
        Assert.Throws<InvalidDataException>(() => LocalArray.Read(ArrayFile()[..^1], "float32"));
        Assert.Throws<InvalidDataException>(() => LocalArray.Read(ArrayFile(order: "True"), "float32", true));
    }

    private static ModelProto SmallGraph()
    {
        var model = Model();
        model.OpsetImport[0].Version = 18;
        model.Graph.Input.Add(Tensor("x", 1, "batch", 1));
        model.Graph.Output.Add(Tensor("prediction", 1, "batch", 1));
        model.Graph.Node.Add(Op("Identity", ["x"], "prediction"));
        return model;
    }

    private static CapturePort InputPort() => new("x", "input", "float32", [new("batch"), new(1)]);

    private static byte[] Proof(LocalModuleBundle bundle, byte[] graph)
    {
        var manifest = new CaptureManifest(1, "onnx", "inference", new("module", bundle.SourceSha256, null),
            [InputPort()], [new("prediction", "output", "float32", [new("batch"), new(1)])],
            new() { ["batch"] = new(1, 4) }, new("model.onnx", graph.Length, Digest(graph), 18, 9))
        {
            Versions = new() { ["torch"] = "2.10.0+cpu" },
            Capture = new("torch.export", [new("x", "placeholder", []), new("result", "output", ["x"])])
            {
                Guards = new(1, [new("x", 0, "batch", 1, 4)], 0)
            }
        };
        var json = JsonSerializer.SerializeToNode(manifest, JsonSerializerOptions.Web)!;
        json["requestSha256"] = bundle.RequestSha256;
        return JsonSerializer.SerializeToUtf8Bytes(json);
    }

    [Fact]
    public async Task OnlyVerifiedPortableGraphWithBoundedPortsCanEnterTheForm()
    {
        var bundle = await Select(Files());
        var graph = SmallGraph().ToByteArray();
        var proof = Proof(bundle, graph);
        var verified = LocalModuleGraph.Verify(bundle, graph, proof, default);
        Assert.Equal("x", Assert.Single(verified.Signature.Inputs).Name);
        Assert.Equal(new long[] { -1, 1 }, Assert.Single(verified.Signature.Outputs).Shape);
        Assert.Equal(Digest(verified.Graph), verified.Sha256);
        var legacy = JsonNode.Parse(proof)!;
        legacy["capture"]!["guards"] = null;
        Assert.Throws<InvalidDataException>(() => LocalModuleGraph.Verify(bundle, graph,
            JsonSerializer.SerializeToUtf8Bytes(legacy), default));
        Assert.Contains("batch", Assert.Single(Parser.Deserialize(verified.Graph).MetadataProps).Value);
        graph[^1] ^= 1;
        Assert.Throws<InvalidDataException>(() => LocalModuleGraph.Verify(bundle, graph, proof, default));
        graph[^1] ^= 1;
        var other = Files();
        other["request.json"] = [.. other["request.json"], 32];
        var changed = await Select(other);
        Assert.Throws<InvalidDataException>(() => LocalModuleGraph.Verify(changed, graph, proof, default));
        var model = SmallGraph();
        model.Graph.Node[0].Domain = "custom";
        graph = model.ToByteArray();
        Assert.Throws<InvalidDataException>(() => LocalModuleGraph.Verify(bundle, graph, Proof(bundle, graph), default));
        model = SmallGraph();
        model.Graph.Output[0].Type.TensorType.Shape.Dim[0].DimParam = "another";
        graph = model.ToByteArray();
        Assert.Throws<InvalidDataException>(() => LocalModuleGraph.Verify(bundle, graph, Proof(bundle, graph), default));
    }

    private static JsonNode DynamicProof(LocalModuleBundle bundle, byte[] array) =>
        JsonSerializer.SerializeToNode(new
        {
            version = 1, runtime = "python", mode = "inference", requestSha256 = bundle.RequestSha256,
            source = new { kind = "module", sha256 = bundle.SourceSha256 },
            inputs = new[] { InputPort() }, dimensions = new { batch = new { min = 1, max = 4 } },
            outputs = new[]
            {
                new { name = "prediction", dtype = "float32", shape = new[] { 2, 1 }, role = "output",
                    file = "output000.npy", bytes = array.Length, sha256 = Digest(array) }
            },
            capture = "never repackage raw diagnostic fields"
        }, JsonSerializerOptions.Web)!;

    [Fact]
    public async Task DynamicResultsAreValidatedAndSavedAsNumericArraysOnly()
    {
        var bundle = await Select(Files(), true);
        byte[] array = ArrayFile();
        var proof = DynamicProof(bundle, array);
        int reads = 0;
        Task<byte[]> Archive() => LocalModuleResults.ArchiveAsync(bundle,
            JsonSerializer.SerializeToUtf8Bytes(proof), (file, maximum, _) =>
            {
                reads++;
                Assert.Equal("output000.npy", file);
                Assert.Equal(array.Length, maximum);
                return Task.FromResult(array);
            }, default);
        using var buffer = new MemoryStream(await Archive());
        using var archive = new ZipArchive(buffer, ZipArchiveMode.Read);
        Assert.Equal(new[] { "output000.npy", "manifest.json" }, archive.Entries.Select(item => item.FullName));
        using var text = new StreamReader(archive.GetEntry("manifest.json")!.Open());
        string index = await text.ReadToEndAsync();
        Assert.Contains(Digest(array), index);
        Assert.DoesNotContain("capture", index);
        proof["outputs"]![0]!["file"] = "../x.npy";
        await Assert.ThrowsAsync<InvalidDataException>(Archive);
        Assert.Equal(1, reads);
        proof["outputs"]![0]!["file"] = "output000.npy";
        array[^1] ^= 1;
        await Assert.ThrowsAsync<InvalidDataException>(Archive);
        proof = DynamicProof(bundle, array);
        proof["outputs"]![0]!["bytes"] = (32 << 20) + 1;
        await Assert.ThrowsAsync<InvalidDataException>(Archive);
        Assert.Equal(2, reads);
    }

    [BridgeParityTests.BridgeTheory]
    [InlineData("desktop-module-inference", false)]
    [InlineData("desktop-module-negative", true)]
    [InlineData("desktop-module-positive", true)]
    public async Task PythonOutputsCrossTheSameDesktopBoundaryAsUserFiles(string sample, bool run)
    {
        string root = Path.Combine(Environment.GetEnvironmentVariable("INFINITEGPU_BRIDGE_FIXTURES")!, sample);
        string[] selected = Directory.GetFiles(root).Where(file => Path.GetFileName(file) is "model.py" or "request.json" ||
            Path.GetExtension(file) == ".npy").ToArray();
        var bundle = await LocalModuleBundle.ReadAsync(selected, run, (file, _, ct) =>
            File.ReadAllBytesAsync(file, ct), default);
        byte[] Output(string name) => File.ReadAllBytes(Path.Combine(root, "out", name));
        float[] Expected(string name) => NumpyTensor.DecodeOwned(name,
            File.ReadAllBytes(Path.Combine(root, "expected", name + ".npy"))).AsTensor<float>().ToArray();
        void Compare(string name, float[] actual)
        {
            var expected = Expected(name);
            Assert.Equal(expected.Length, actual.Length);
            for (int i = 0; i < actual.Length; i++)
                Assert.InRange(Math.Abs(expected[i] - actual[i]), 0, 1e-5f);
        }

        var proof = Output("manifest.json");
        if (run)
        {
            byte[] data = await LocalModuleResults.ArchiveAsync(bundle, proof,
                (file, _, _) => Task.FromResult(Output(file)), default);
            using var zip = new ZipArchive(new MemoryStream(data), ZipArchiveMode.Read);
            using var index = JsonDocument.Parse(zip.GetEntry("manifest.json")!.Open());
            Assert.Equal(4, index.RootElement.GetProperty("outputs").GetArrayLength());
            foreach (var item in index.RootElement.GetProperty("outputs").EnumerateArray())
            {
                string name = item.GetProperty("name").GetString()!;
                using var values = new MemoryStream();
                await using var entry = zip.GetEntry(item.GetProperty("file").GetString()!)!.Open();
                await entry.CopyToAsync(values);
                Compare(name, NumpyTensor.DecodeOwned(name, values.ToArray()).AsTensor<float>().ToArray());
            }
            return;
        }
        var result = LocalModuleGraph.Verify(bundle, Output("model.onnx"), proof, default);
        var inputs = result.Signature.Inputs.Select(port => NumpyTensor.DecodeOwned(port.Name,
            File.ReadAllBytes(Path.Combine(root, port.Name + ".npy")))).ToArray();
        var stages = Compiler.Compile(result.Graph, inputs, 1L << 28, 2);
        Assert.Equal(2, stages.Count);
        var outputs = Inference.Compare(result.Graph, stages, inputs);
        foreach (var port in result.Signature.Outputs)
            Compare(port.Name, outputs[port.Name].AsTensor<float>().ToArray());
    }
}
