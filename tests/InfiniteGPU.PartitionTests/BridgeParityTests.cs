using System.Text.Json;
using Google.Protobuf;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using Xunit.Abstractions;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

/// <summary>Fixtures are generated offline with tools/model_bridge/tests/{fixtures,onnx_fixtures}.py.</summary>
public sealed partial class BridgeParityTests(ITestOutputHelper log)
{
    internal sealed class BridgeTheoryAttribute : TheoryAttribute
    {
        public BridgeTheoryAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("INFINITEGPU_BRIDGE_FIXTURES")))
                Skip = "Set INFINITEGPU_BRIDGE_FIXTURES to the generated CPU fixture directory.";
        }
    }

    [BridgeTheory]
    [InlineData("gradients")]
    [InlineData("onnx-gradients")]
    [InlineData("onnx-classification")]
    [InlineData("onnx-scalar")]
    [InlineData("transformers")]
    [InlineData("registry-vision")]
    [InlineData("composite-media")]
    [InlineData("legacy-sequence")]
    [InlineData("generation-causal")]
    [InlineData("generation-seq2seq")]
    [InlineData("generation-image")]
    [InlineData("generation-audio")]
    [InlineData("processor-text")]
    [InlineData("processor-vision")]
    [InlineData("processor-audio")]
    [InlineData("processor-audio-features")]
    [InlineData("processor-clip")]
    [InlineData("processor-clap")]
    [InlineData("conversion-chunk")]
    [InlineData("conversion-merge")]
    [InlineData("conversion-transpose")]
    [InlineData("conversion-component")]
    [InlineData("conversion-pipeline")]
    [InlineData("vision")]
    [InlineData("audio")]
    [InlineData("video")]
    [InlineData("video-chain/text_encoder")]
    [InlineData("video-chain/transformer")]
    [InlineData("video-chain/vae")]
    [InlineData("pipeline-image")]
    [InlineData("pipeline-text")]
    [InlineData("pipeline-still")]
    [InlineData("packed")]
    [InlineData("local-headers")]
    [InlineData("peft")]
    [InlineData("lora-layout")]
    [InlineData("lora-projection")]
    [InlineData("fusion")]
    [InlineData("fusion-linear")]
    public async Task ValidateAndExecuteExport(string sample)
    {
        var root = Path.Combine(Environment.GetEnvironmentVariable("INFINITEGPU_BRIDGE_FIXTURES")!, sample);
        string folder = Path.Combine(root, "out");
        var graph = await File.ReadAllBytesAsync(Path.Combine(folder, "model.onnx"));
        var proof = await File.ReadAllBytesAsync(Path.Combine(folder, "manifest.json"));
        var manifest = CaptureManifest.Verify(proof, graph);
        if (sample.StartsWith("conversion-", StringComparison.Ordinal))
        {
            var groups = manifest.Capture!.WeightConversions!;
            Assert.NotEmpty(groups);
            int files = sample switch { "conversion-component" => 1, "conversion-pipeline" => 3, _ => 2 };
            Assert.Equal(files, manifest.ExternalWeights!.Select(w => w.File).Distinct().Count());
            if (sample == "conversion-transpose")
                Assert.All(groups, g =>
                {
                    Assert.Equal(["Transpose"], g.Operations);
                    Assert.Equal(g.Sources, g.Targets);
                });
            else Assert.Contains(groups, g => g.Sources.Length != g.Targets.Length);
        }
        if (manifest.Capture?.Nodes != null)
        {
            var calls = manifest.Capture.Resolve(manifest.Versions!["torch"], LibrarySchemas.Standard);
            Assert.Contains(calls, c => c.Schema is { Dialect: "aten" });
        }
        var model = new OnnxEnvelope(true, true, default).Read(graph);
        OnnxCapture.Check(model, manifest);
        var input = manifest.Inputs.Where(p => !p.Default).Select(p =>
            NumpyTensor.DecodeOwned(p.Name, File.ReadAllBytes(Path.Combine(root, p.Name + ".npy")))).ToArray();
        if (manifest.Source.Kind is "transformers" or "diffusers" || sample == "local-headers")
        {
            var temp = Directory.CreateTempSubdirectory("InfiniteGPU-Captured-");
            try
            {
                if (sample is "pipeline-text" or "pipeline-image" or "pipeline-still" or "conversion-pipeline")
                {
                    graph = await PipelineAsync(root, temp, graph, proof, manifest);
                }
                else if (sample.StartsWith("processor-", StringComparison.Ordinal) || manifest.Capture?.Generation != null)
                {
                    graph = await ProcessorAsync(root, temp, graph, proof, manifest, input);
                }
                else if (sample == "composite-media")
                {
                    var request = await File.ReadAllBytesAsync(Path.Combine(root, "request.json"));
                    graph = await ReferenceGraphAsync(root, graph, proof, manifest, selected =>
                    {
                        selected.VerifyRequest(request);
                        selected.RequireExportGuards();
                        Assert.Equal(["pixel_values", "decoder_input_ids"], selected.Inputs.Select(p => p.Name));
                        Assert.Equal(["logits", "encoder_last_hidden_state"], selected.Outputs.Select(p => p.Name));
                        Assert.Equal(2, selected.Capture!.OmittedState!.Parameters.Length);
                    });
                }
                else if (sample == "registry-vision")
                {
                    var request = await File.ReadAllBytesAsync(Path.Combine(root, "request.json"));
                    graph = await ReferenceGraphAsync(root, graph, proof, manifest, selected =>
                    {
                        selected.VerifyRequest(request);
                        Assert.Equal("ViTForImageClassification", selected.Source.ClassName);
                        Assert.Equal(new LibraryResolution(1, "registry-weights", 3, 1), selected.Source.Resolution);
                    });
                }
                else if (sample == "local-headers")
                {
                    graph = await ModuleAsync(root, temp, graph, proof);
                }
                else if (sample is "peft" or "lora-layout" or "lora-projection")
                {
                    var layout = sample == "peft" ? null :
                        new LowRankLayout("tuned-variable.safetensors", "diffusion_model.", "alphaOverRank");
                    if (sample == "lora-projection")
                    {
                        const string layer = "bert.encoder.layer.0.";
                        const string attention = layer + "attention.self.";
                        layout = layout! with
                        {
                            Alpha = 6,
                            Projections =
                            [
                                new("packed", [attention + "query", attention + "key", attention + "value"],
                                    [2, 3, 4], [1, 0, 2]),
                                new("paired", [layer + "intermediate.dense"], Chunks: [1, 0])
                            ]
                        };
                    }
                    graph = await AdapterAsync(root, temp, graph, proof, input, layout);
                }
                else
                {
                    graph = await LibraryAsync(root, temp, graph, proof, model, manifest);
                }
            }
            finally { temp.Delete(true); }
        }
        var stages = Compiler.Compile(graph, input, 1L << 28, 2);
        Assert.Equal(2, stages.Count);
        var outputs = Inference.Compare(graph, stages, input);
        if (sample is "vision" or "audio" or "video" or "video-chain/text_encoder" or "video-chain/transformer"
            or "lora-layout" or "lora-projection")
            VerifyAttention(sample, graph, input);
        using var oracle = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(root, "expected.json")));
        foreach (var port in manifest.Outputs)
        {
            var expected = oracle.RootElement.GetProperty(port.Name);
            var shape = expected.GetProperty("shape").EnumerateArray().Select(d => d.GetInt32()).ToArray();
            if (port.Dtype == "int64")
            {
                var integers = outputs[port.Name].AsTensor<long>();
                Assert.Equal(shape, integers.Dimensions.ToArray());
                Assert.Equal(FlattenIntegers(expected.GetProperty("values")), integers.ToArray());
                continue;
            }
            var actual = outputs[port.Name].AsTensor<float>();
            Assert.Equal(shape, actual.Dimensions.ToArray());
            float[] values = Flatten(expected.GetProperty("values")).ToArray();
            Assert.Equal(values.LongLength, actual.Length);
            float max = actual.Zip(values, (a, b) => MathF.Abs(a - b)).Max();
            log.WriteLine($"{sample}/{port.Name}: max abs error {max:E4}");
            Assert.InRange(max, 0, 1e-5f);
        }
    }

    private static async Task<byte[]> ModuleAsync(string root, DirectoryInfo temp, byte[] graph, byte[] proof)
    {
        const int limit = 1 << 20;
        const string repository = "other/unseen";
        const string index = "model.safetensors.index.json";
        string revision = new('9', 40);
        using var hub = new HubClient(new RepositoryFixture(
            new RepositoryFixture.Snapshot(repository, revision, Path.Combine(root, "reference"))));
        var files = new[] { "model.py", "request.json" }.Select(f => Path.Combine(root, f)).ToArray();
        var module = await LocalModuleBundle.ReadAsync(files, false, (p, _, ct) => File.ReadAllBytesAsync(p, ct), default);
        var state = await hub.SnapshotForModuleAsync(repository, revision, index, module.SourceBytes, limit, default);
        using var identity = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, "identity.json")));
        Assert.Equal(identity.RootElement.GetProperty("trust").GetString(), module.SourceSha256);
        Assert.Equal(identity.RootElement.GetProperty("source").GetString(), state.Fingerprint());
        var staged = module.WithExternalState(state);
        var folder = temp.CreateSubdirectory("staged");
        staged.Stage(folder.FullName, default);
        Assert.Equal(File.ReadAllBytes(Path.Combine(root, "prepared", "request.json")),
            File.ReadAllBytes(Path.Combine(folder.FullName, "request.json")));
        Assert.Throws<InvalidDataException>(() => LocalModuleGraph.Bind(module, state, graph, proof, limit, default));
        Assert.Throws<InvalidDataException>(() => module.WithExternalState(state with
        {
            MetadataFiles = new Dictionary<string, byte[]> { ["module"] = [0] }
        }));
        await Assert.ThrowsAsync<InvalidDataException>(() => hub.SnapshotForModuleAsync(repository, revision,
            "../" + index, module.SourceBytes, limit, default));
        var bound = LocalModuleGraph.Bind(staged, state, graph, proof, limit, default);
        var package = state.BindGraph(bound);
        var path = Path.Combine(temp.FullName, "model.onnx");
        await File.WriteAllBytesAsync(path, bound);
        using var stream = new MemoryStream(bound);
        Assert.NotNull(await PinnedOnnxPackage.InspectAsync(hub, package, stream, limit, limit, default));
        var merged = await OnnxPackage.PrepareAsync(hub, package, path, temp.FullName, limit, default);
        return await File.ReadAllBytesAsync(merged.Path);
    }

    private static async Task<byte[]> PipelineAsync(string root, DirectoryInfo temp, byte[] graph, byte[] proof,
        CaptureManifest manifest)
    {
        const string repository = "another/exported-pipeline";
        const int limit = 8 << 20;
        using var hub = new HubClient(new RepositoryFixture(
            new RepositoryFixture.Snapshot(repository, manifest.Source.Revision!, Path.Combine(root, "reference"))));
        var source = await hub.SnapshotPipelineAsync(repository, manifest.Source.Revision!, limit, default);
        Assert.True(source.IsPipeline);
        bool still = manifest.Source.Task == "text-to-image";
        Assert.Equal(["text_encoder", still ? "unet" : "transformer", "vae"], source.Shards.Select(s => s.Component));
        var generation = new LibraryGeneration(manifest.Source.Task!, "yellow cube", "gray", 16, 16,
            still ? null : 5, still ? 2 : 3, 2, still ? null : 8);
        _ = generation.Options();
        var tokens = generation.Inputs(source, manifest);
        Assert.Equal(8, tokens["input_ids"].Length);
        Assert.Throws<InvalidDataException>(() => (generation with { Steps = 9 }).Inputs(source, manifest));
        Assert.Throws<InvalidDataException>(() => (generation with { Guidance = 1 }).Options());
        var badTrace = manifest.Capture!.Pipeline! with
        {
            Tokens = new Dictionary<string, long[]>(tokens) { ["input_ids"] = [42] }
        };
        Assert.Throws<InvalidDataException>(() => generation.Inputs(source, manifest with
        {
            Capture = manifest.Capture with { Pipeline = badTrace }
        }));
        var staged = temp.CreateSubdirectory("meta");
        source.WriteLibraryFiles(staged.FullName);
        foreach (var file in staged.EnumerateFiles("*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(staged.FullName, file.FullName);
            Assert.Equal(await File.ReadAllBytesAsync(Path.Combine(root, "snapshot", relative)),
                await File.ReadAllBytesAsync(file.FullName));
        }
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            hub.SnapshotPipelineAsync(repository, manifest.Source.Revision!, source.Shards.Sum(s => s.Bytes) - 1, default));
        var badFiles = new Dictionary<string, byte[]>(source.MetadataFiles!) { ["encoder/../untrusted"] = [42] };
        Assert.Throws<InvalidDataException>(() => (source with { MetadataFiles = badFiles }).WriteLibraryFiles(staged.FullName));
        var bound = OnnxCapture.Bind(source, graph, proof, limit, default);
        var remote = source.BindGraph(bound);
        var path = Path.Combine(temp.FullName, "complete.onnx");
        await File.WriteAllBytesAsync(path, bound);
        using var stream = new MemoryStream(bound);
        var pinned = await PinnedOnnxPackage.InspectAsync(hub, remote, stream, limit, limit, default);
        Assert.Equal(source.Shards.Sum(s => s.Bytes), pinned!.WeightBytes);
        var package = await OnnxPackage.PrepareAsync(hub, remote, path, temp.FullName, limit, default);
        return await File.ReadAllBytesAsync(package.Path);
    }

    private static async Task<byte[]> LibraryAsync(string root, DirectoryInfo temp, byte[] graph, byte[] proof,
        ModelProto model, CaptureManifest manifest)
    {
        var source = Path.Combine(root, "snapshot");
        var hubRoot = temp.CreateSubdirectory("mock");
        var config = Directory.EnumerateFiles(source, "config.json", SearchOption.AllDirectories).Single();
        string role = Path.GetRelativePath(source, Path.GetDirectoryName(config)!);
        var module = role == "." ? hubRoot : hubRoot.CreateSubdirectory(role);
        var index = Directory.EnumerateFiles(source, "*model_index.json").SingleOrDefault();
        if (index != null) File.Copy(index, Path.Combine(hubRoot.FullName, Path.GetFileName(index)));
        File.Copy(config, Path.Combine(module.FullName, "config.json"));
        var names = new Dictionary<string, string>();
        foreach (var file in Directory.GetFiles(Path.Combine(root, "out"), "*.safetensors"))
        {
            File.Copy(file, Path.Combine(module.FullName, Path.GetFileName(file)));
            foreach (var tensor in model.Graph.Initializer.Where(t => t.ExternalData.Any(d =>
                d.Key == "location" && d.Value == Path.GetFileName(file))))
                names.Add(tensor.Name, Path.GetFileName(file));
        }
        Assert.NotEmpty(names);
        await File.WriteAllBytesAsync(Path.Combine(module.FullName, "model.safetensors.index.json"),
            JsonSerializer.SerializeToUtf8Bytes(new { weight_map = names }));
        using var hub = new HubClient(new RepositoryFixture(
            new RepositoryFixture.Snapshot(RepositoryFixture.Repository, manifest.Source.Revision!, hubRoot.FullName)));
        string selector = RepositoryFixture.Repository + (role == "." ? "" : "/" + role);
        var snapshot = await hub.SnapshotAsync(selector, manifest.Source.Revision!, 1 << 20, default, includeLibraryIndex: true);
        var metadata = temp.CreateSubdirectory("staged");
        snapshot.WriteLibraryFiles(metadata.FullName);
        Assert.Equal(File.ReadAllBytes(config), File.ReadAllBytes(Path.Combine(metadata.FullName, role, "config.json")));
        if (index != null)
        {
            Assert.Equal(role, snapshot.Component?.Name);
            Assert.Equal(File.ReadAllBytes(index), File.ReadAllBytes(Path.Combine(metadata.FullName, Path.GetFileName(index))));
        }
        var header = OnnxCapture.Bind(snapshot, graph, proof, 1 << 20, default);
        var pinned = snapshot.BindGraph(header);
        var path = Path.Combine(temp.FullName, "model.onnx");
        await File.WriteAllBytesAsync(path, header);
        var merged = await OnnxPackage.PrepareAsync(hub, pinned, path, temp.FullName, 1 << 20, default);
        return await File.ReadAllBytesAsync(merged.Path);
    }

    private static async Task<byte[]> AdapterAsync(string root, DirectoryInfo temp, byte[] graph, byte[] proof,
        NamedOnnxValue[] feeds, LowRankLayout? layout)
    {
        const string repo = "offline-tests/tiny-bert";
        const string adapter = "offline-tests/tiny-bert-rslora";
        string baseRevision = new('4', 40), revision = new('5', 40);
        const int limit = 1 << 20;
        using var hub = new HubClient(new RepositoryFixture(
            new RepositoryFixture.Snapshot(repo, baseRevision, Path.Combine(root, "reference")),
            new RepositoryFixture.Snapshot(adapter, revision, Path.Combine(root, "reference-adapter"))));
        var snapshot = await hub.SnapshotWithAdapterAsync(adapter, revision, $"{repo}@{baseRevision}", .625, limit, default,
            layout: layout);
        if (layout == null)
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                hub.SnapshotWithAdapterAsync(adapter, revision, "unrelated/base", 1, limit, default));
        else
            Assert.Equal(File.ReadAllBytes(Path.Combine(root, "adapter-00000", "adapter_config.json")),
                Assert.Single(snapshot.Adapters).Configuration);
        var added = Assert.Single(snapshot.Adapters);
        Assert.Throws<InvalidDataException>(() => OnnxCapture.Bind(snapshot with { Adapters = [added with { Scale = 1 }] },
            graph, proof, limit, default));
        var header = OnnxCapture.Bind(snapshot, graph, proof, limit, default);
        var source = snapshot.BindGraph(header);
        using var stream = new MemoryStream(header);
        var package = await PinnedOnnxPackage.InspectAsync(hub, source, stream, limit, limit, default);
        Assert.NotNull(package);
        Assert.Equal(added.PinnedFile, Assert.Single(package.WeightOrigins!));
        var index = await PinnedOnnxPackage.PrepareAsync(hub, package, header, default);
        Assert.Equal(2, index.Files.Count);
        var spec = new OnnxCompilationDto(limit, 16, package, limit);
        var stages = Compiler.CompileSource(index.Graph, feeds, 0, null, 2, default, 1, [new(limit, 1L << 30)],
            spec, index.Files).ToArray();
        Assert.Equal(2, stages.Length);
        var expanded = new List<CompiledOnnxStage>();
        foreach (var stage in stages)
            expanded.Add(stage with { ModelBytes = await PinnedOnnxPackage.ExpandAsync(hub,
                spec with { MaxStageModelBytes = stage.MaterializedBytes }, stage.ModelBytes, default, _ => { }) });
        await Assert.ThrowsAsync<InvalidDataException>(() => PinnedOnnxPackage.PrepareAsync(hub,
            package with { WeightOrigins = ["https://other.invalid/file.safetensors"] }, header, default));
        var path = Path.Combine(temp.FullName, "combined.onnx");
        await File.WriteAllBytesAsync(path, header);
        var merged = await OnnxPackage.PrepareAsync(hub, source, path, temp.FullName, limit, default);
        byte[] full = await File.ReadAllBytesAsync(merged.Path);
        Inference.Compare(full, expanded, feeds);
        return full;
    }

    private static IEnumerable<long> FlattenIntegers(JsonElement item) =>
        ProcessorFixture.FlattenIntegers(item);

    private static IEnumerable<float> Flatten(JsonElement item) =>
        item.ValueKind == JsonValueKind.Array ? item.EnumerateArray().SelectMany(Flatten) : [item.GetSingle()];
}
