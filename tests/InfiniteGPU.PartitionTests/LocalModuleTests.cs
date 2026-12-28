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

public sealed partial class LocalModuleTests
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

    private static Task<LocalModuleBundle> Wizard(Dictionary<string, byte[]> files, bool export = false) =>
        LocalModuleBundle.ReadAsync(files.Keys.ToArray(), !export, (file, _, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            Assert.DoesNotContain(".npy", file, StringComparison.OrdinalIgnoreCase);
            return Task.FromResult(files[file].ToArray());
        }, default, editableInputs: !export, omitSamples: export);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WizardReadsNoTensorUntilInputsAndRequiresCompleteSelection(bool fileReference)
    {
        var files = Files();
        await Assert.ThrowsAsync<InvalidDataException>(() => Wizard(files));
        files.Remove("x.npy");
        var request = JsonNode.Parse(files["request.json"])!.AsObject();
        if (!fileReference) request["inputs"]![0]!.AsObject().Remove("file");
        request["positional"] = true;
        files["request.json"] = JsonSerializer.SerializeToUtf8Bytes(request);
        await Assert.ThrowsAsync<InvalidDataException>(() => Select(files, run: true));
        var draft = await Wizard(files);
        var empty = Assert.Single(draft.Review.Inputs);
        Assert.False(empty.HasValue);
        Assert.Equal(0, empty.Bytes);
        Assert.Equal(new long[] { 2, 1 }, empty.Shape);
        Assert.Equal(2, draft.Review.FileCount);
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-Inputs-");
        try
        {
            Assert.Throws<InvalidDataException>(() => draft.Stage(root.FullName, default));
            Assert.Empty(root.EnumerateFiles());
            byte[] replacement = ArrayFile();
            var ready = await draft.WithInputsAsync(new Dictionary<string, byte[]> { ["x"] = replacement }, default);
            Array.Clear(replacement);
            Assert.True(Assert.Single(ready.Review.Inputs).HasValue);
            Assert.Equal(new long[] { 2, 1 }, ready.Review.Inputs[0].Shape);
            Assert.Equal(3, ready.Review.FileCount);
            Assert.Equal(draft.SourceSha256, ready.SourceSha256);
            Assert.Equal(Digest(files["request.json"]), draft.RequestSha256);
            Assert.NotEqual(draft.RequestSha256, ready.RequestSha256);
            Assert.False(draft.Review.Inputs[0].HasValue);
            ready.Stage(root.FullName, default);
            var staged = JsonNode.Parse(await File.ReadAllBytesAsync(Path.Combine(root.FullName, "request.json")))!;
            string filename = staged["inputs"]![0]!["file"]!.GetValue<string>();
            Assert.Equal(ArrayFile(), await File.ReadAllBytesAsync(Path.Combine(root.FullName, filename)));
            request["inputs"]![0]!["file"] = filename;
            Assert.True(JsonNode.DeepEquals(request, staged));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task InputReplacementChecksThePortSetTheDeclaredShapeAndTheFullNpy()
    {
        var files = Files();
        files.Remove("x.npy");
        var draft = await Wizard(files);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            draft.WithInputsAsync(new Dictionary<string, byte[]>(), default));
        await Assert.ThrowsAsync<InvalidDataException>(() => draft.WithInputsAsync(
            new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase) { ["X"] = ArrayFile() }, default));
        foreach (byte[] invalid in new[] { ArrayFile("<i4"), ArrayFile("|O"), ArrayFile()[..^1], new byte[0] })
            await Assert.ThrowsAsync<InvalidDataException>(() => draft.WithInputsAsync(
                new Dictionary<string, byte[]> { ["x"] = invalid }, default));
        byte[] wrongShape = ArrayFile();
        "(1, 2)"u8.CopyTo(wrongShape.AsSpan(wrongShape.AsSpan().IndexOf("(2, 1)"u8)));
        await Assert.ThrowsAsync<ArgumentException>(() => draft.WithInputsAsync(
            new Dictionary<string, byte[]> { ["x"] = wrongShape }, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            draft.WithInputsAsync(new Dictionary<string, byte[]> { ["x"] = ArrayFile() }, new(true)));
        Assert.False(draft.Review.Inputs[0].HasValue);
    }

    [Fact]
    public async Task ManualValuesAreBoundByTheSameStrictSnapshotAsSelectedNpyFiles()
    {
        var files = Files();
        files.Remove("x.npy");
        var draft = await Wizard(files);
        var input = Assert.Single(draft.Review.Inputs);
        var manual = ModuleInputCodec.EncodeJson(input, "[[3.25],[0]]", 1024, default);
        var ready = await draft.WithInputsAsync(new Dictionary<string, byte[]> { [input.Name] = manual }, default);
        Assert.True(ready.Review.Inputs[0].HasValue);
        Assert.Equal(input.Shape, ready.Review.Inputs[0].Shape.AsEnumerable());
        Assert.Equal(Digest(manual), ready.Files.Single(f => f.Name.EndsWith(".npy", StringComparison.Ordinal)).Sha256);
    }

    [Fact]
    public async Task SymbolicDisplayExamplesRespectRelationsButDoNotFreezeNpyDimensions()
    {
        var files = Files();
        files.Remove("x.npy");
        var request = JsonNode.Parse(files["request.json"])!.AsObject();
        request["dimensions"]!["batch"]!["example"] = 3;
        request["dimensions"]!["width"] = new JsonObject { ["min"] = 1, ["max"] = 7 };
        request["relations"] = new JsonObject
        {
            ["width"] = new JsonObject { ["base"] = "batch", ["scale"] = 2, ["offset"] = -1 }
        };
        request["inputs"]![0]!["shape"]![1] = "width";
        files["request.json"] = JsonSerializer.SerializeToUtf8Bytes(request);
        var draft = await Wizard(files);
        var input = Assert.Single(draft.Review.Inputs);
        Assert.Equal(new long[] { 3, 5 }, input.Shape);
        await Assert.ThrowsAsync<ArgumentException>(() => draft.WithInputsAsync(
            new Dictionary<string, byte[]> { ["x"] = ArrayFile() }, default));
        var npy = NumpyTensor.Encode(new float[] { 1, 2, 3, 4, 5, 6 }, [2, 3], 1024);
        var ready = await draft.WithInputsAsync(new Dictionary<string, byte[]> { ["x"] = npy }, default);
        Assert.Equal(new long[] { 2, 3 }, Assert.Single(ready.Review.Inputs).Shape);
    }

    [Theory]
    [InlineData(true, false, false, true)]
    [InlineData(false, false, true, false)]
    [InlineData(true, true, true, false)]
    [InlineData(false, true, true, true)]
    [InlineData(true, false, true, true)]
    public async Task WizardInputModesCannotBypassTrainingOrDynamicChecks(bool run, bool training, bool edit, bool omit)
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => LocalModuleBundle.ReadAsync(
            ["request.json", "model.py"], run, (_, _, _) => throw new InvalidOperationException("Unexpected file read."),
            default, prepareTraining: training, editableInputs: edit, omitSamples: omit));
    }

    [Fact]
    public async Task SgdModelSelectionDropsLegacySamplePathsWithoutReadingTrainingData()
    {
        var files = Files();
        var request = JsonNode.Parse(files["request.json"])!.AsObject();
        request["training"] = new JsonObject { ["loss"] = "prediction", ["artifacts"] = "sgd" };
        files["request.json"] = JsonSerializer.SerializeToUtf8Bytes(request);
        Task<LocalModuleBundle> Read(bool omit) => LocalModuleBundle.ReadAsync(files.Keys.ToArray(), false,
            (name, _, _) =>
            {
                Assert.DoesNotContain(".npy", name, StringComparison.OrdinalIgnoreCase);
                return Task.FromResult(files[name]);
            }, default, prepareTraining: true, omitSamples: omit);
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(true));
        files.Remove("x.npy");
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(false));
        var bundle = await Read(true);
        Assert.True(bundle.PreparesTraining);
        Assert.Equal("prediction", bundle.Loss);
        Assert.Equal(2, bundle.Files.Count);
        request["inputs"]![0]!.AsObject().Remove("file");
        Assert.True(JsonNode.DeepEquals(request, JsonNode.Parse(bundle.RequestBytes)));
    }

    [Fact]
    public async Task AliasReferencesCannotMergeNewInputsOrOverrideSharedDimensionChecks()
    {
        var files = Files();
        files.Remove("x.npy");
        var request = JsonNode.Parse(files["request.json"])!.AsObject();
        var inputs = request["inputs"]!.AsArray();
        var duplicate = inputs[0]!.DeepClone();
        duplicate["name"] = "X";
        inputs.Add(duplicate);
        files["request.json"] = JsonSerializer.SerializeToUtf8Bytes(request);
        var draft = await Wizard(files);
        var first = ArrayFile();
        var second = ArrayFile();
        second[^1] ^= 0x80;
        var selections = new Dictionary<string, byte[]> { ["x"] = first, ["X"] = second };
        var ready = await draft.WithInputsAsync(selections, default);
        var ports = JsonNode.Parse(ready.RequestBytes)!["inputs"]!.AsArray();
        string x = ports[0]!["file"]!.GetValue<string>();
        string upper = ports[1]!["file"]!.GetValue<string>();
        Assert.False(string.Equals(x, upper, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(Digest(first), ready.Files.Single(f => f.Name == x).Sha256);
        Assert.Equal(Digest(second), ready.Files.Single(f => f.Name == upper).Sha256);
        Assert.Equal(4, ready.Review.FileCount);
        byte[] shorter = first[..^4];
        "(1, 1)"u8.CopyTo(shorter.AsSpan(shorter.AsSpan().IndexOf("(2, 1)"u8)));
        selections["X"] = shorter;
        await Assert.ThrowsAsync<ArgumentException>(() => draft.WithInputsAsync(selections, default));
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("string")]
    [InlineData("too-large")]
    [InlineData("bad-bounds")]
    [InlineData("training")]
    [InlineData("untrusted-path")]
    public async Task ModelStepRejectsUnusableInputsAndDisallowsTrainingDrafts(string scenario)
    {
        var files = Files();
        files.Remove("x.npy");
        var request = JsonNode.Parse(files["request.json"])!.AsObject();
        var input = request["inputs"]![0]!;
        switch (scenario)
        {
            case "too-large": input["shape"]![0] = int.MaxValue; break;
            case "bad-bounds": request["dimensions"]!["batch"]!["min"] = 20; break;
            case "training": request["training"] = new JsonObject { ["loss"] = "prediction" }; break;
            case "untrusted-path": input["file"] = "../x.npy"; break;
            default: input["dtype"] = scenario; break;
        }
        files["request.json"] = JsonSerializer.SerializeToUtf8Bytes(request);
        await Assert.ThrowsAsync<InvalidDataException>(() => Wizard(files));
    }

    [Fact]
    public async Task ExportForStudioAndTemplatesRemovesOnlySampleReferences()
    {
        var files = Files();
        await Assert.ThrowsAsync<InvalidDataException>(() => Wizard(files, export: true));
        files.Remove("x.npy");
        await Assert.ThrowsAsync<InvalidDataException>(() => Select(files));
        var expected = JsonNode.Parse(files["request.json"])!.AsObject();
        expected["positional"] = true;
        expected["source"]!["weights"] = "state.safetensors";
        files["state.safetensors"] = [3, 5, 7];
        files["request.json"] = JsonSerializer.SerializeToUtf8Bytes(expected);
        var exported = await Wizard(files, export: true);
        Assert.False(exported.Dynamic);
        Assert.Equal(3, exported.Files.Count);
        expected["inputs"]![0]!.AsObject().Remove("file");
        Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(exported.RequestBytes)));
        Assert.Equal(Digest(exported.RequestBytes), exported.RequestSha256);
        Assert.NotEqual(Digest(files["request.json"]), exported.RequestSha256);
        Assert.Equal(Digest(files["state.safetensors"]), exported.Files.Single(f => f.Name == "state.safetensors").Sha256);
        await Assert.ThrowsAsync<InvalidDataException>(() => exported.WithInputsAsync(
            new Dictionary<string, byte[]> { ["x"] = ArrayFile() }, default));
        files["request.json"] = JsonSerializer.SerializeToUtf8Bytes(expected);
        var alreadyClean = await Wizard(files, export: true);
        Assert.Equal(Digest(files["request.json"]), alreadyClean.RequestSha256);
        expected["inputs"]![0]!["file"] = null;
        files["request.json"] = JsonSerializer.SerializeToUtf8Bytes(expected);
        var noSample = await Wizard(files, export: true);
        Assert.Equal(alreadyClean.RequestSha256, noSample.RequestSha256);
    }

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

    [Fact]
    public async Task DelegatedReviewExposesOnlyLogicalPortsWithBoundShapesAndDistinctFileCount()
    {
        const string privateName = "private_sample.npy";
        var files = Files(privateName);
        files[privateName] = files["x.npy"];
        files.Remove("x.npy");
        var request = JsonNode.Parse(files["request.json"])!.AsObject();
        var inputs = request["inputs"]!.AsArray();
        var second = inputs[0]!.DeepClone();
        second["name"] = "features";
        inputs.Add(second);
        request["outputs"]!.AsArray().Add("confidence");
        files["request.json"] = JsonSerializer.SerializeToUtf8Bytes(request);
        var bundle = await Select(files, run: true);
        var serialized = JsonSerializer.SerializeToNode(bundle.Review, JsonSerializerOptions.Web);
        var expected = JsonSerializer.SerializeToNode(new
        {
            inputs = new[]
            {
                new { name = "x", dtype = "float32", shape = new[] { 2, 1 }, bytes = files[privateName].Length, hasValue = true },
                new { name = "features", dtype = "float32", shape = new[] { 2, 1 }, bytes = files[privateName].Length, hasValue = true }
            },
            outputs = new[] { "prediction", "confidence" },
            fileCount = 3
        });
        Assert.True(JsonNode.DeepEquals(expected, serialized));
        var export = await Select(files);
        Assert.Throws<InvalidDataException>(() => export.Review);
        files[privateName] = files[privateName][..^1];
        await Assert.ThrowsAsync<InvalidDataException>(() => Select(files, run: true));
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
