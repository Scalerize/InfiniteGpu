using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using Microsoft.ML.OnnxRuntime;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed partial class BridgeParityTests
{
    [BridgeTheory]
    [InlineData("tree-graph", 5)]
    [InlineData("tree-affine", 4)]
    [InlineData("guards-affine", 4)]
    [InlineData("guards-singleton", 4)]
    [InlineData("guards-decomposition", 4)]
    [InlineData("cache-static", 8)]
    [InlineData("cache-dynamic", 8)]
    public async Task StructuredForward(string sample, int count)
    {
        string root = Path.Combine(Environment.GetEnvironmentVariable("INFINITEGPU_BRIDGE_FIXTURES")!, sample);
        byte[] Read(string file) => File.ReadAllBytes(Path.Combine(root, "out", file));
        byte[] graph = Read("model.onnx"), proof = Read("manifest.json");
        var manifest = CaptureManifest.Verify(proof, graph);
        if (sample.StartsWith("guards-", StringComparison.Ordinal))
        {
            manifest.RequireExportGuards();
            Assert.NotNull(manifest.Capture?.Guards);
            if (sample == "guards-singleton")
                Assert.True(manifest.Capture.Guards.Singleton is { Input: "x", Axis: 0, Symbol: "rows" });
            if (sample == "guards-decomposition")
            {
                var lowered = manifest.Capture.Decomposition;
                Assert.NotNull(lowered);
                Assert.Equal(["aten.repeat_interleave.self_int"], lowered.Operators);
                Assert.True(lowered.SourceNodes > 0 && lowered.LoweredNodes > lowered.SourceNodes);
            }
        }
        byte[] request = File.ReadAllBytes(Path.Combine(root, "request.json"));
        manifest.VerifyRequest(request);
        bool decoder = manifest.Source.Kind == "transformers";
        if (decoder) graph = await StateGraphAsync(root, graph, proof, manifest, request);
        else
        {
            var files = Directory.GetFiles(root).Where(p => Path.GetFileName(p) is
                "request.json" or "model.py" or "state.safetensors" || Path.GetExtension(p) == ".npy").ToArray();
            var module = await LocalModuleBundle.ReadAsync(files, false, (p, _, ct) => File.ReadAllBytesAsync(p, ct), default);
            graph = LocalModuleGraph.Verify(module, graph, proof, default).Graph;
            if (manifest.Relations != null)
            {
                var changed = JsonNode.Parse(proof)!.AsObject();
                Assert.True(changed.Remove("relations"));
                Assert.Throws<InvalidDataException>(() =>
                    LocalModuleGraph.Verify(module, Read("model.onnx"), System.Text.Encoding.UTF8.GetBytes(changed.ToJsonString()), default));
            }
        }

        Assert.Equal(manifest.Relations != null,
            Parser.Deserialize(graph).MetadataProps.Any(m => m.Key == OnnxConstraints.RelationsKey));
        var admission = new ExecutionAdmission(graph, 1 << 28, 1 << 24, default);
        var cases = Directory.GetDirectories(Path.Combine(root, "cases")).Order(StringComparer.Ordinal).Prepend(root).ToArray();
        Assert.Equal(count, cases.Length);
        Dictionary<string, NamedOnnxValue>? previous = null;
        float maximum = 0;
        long peak = 0;
        for (int i = 0; i < cases.Length; i++)
        {
            NamedOnnxValue Load(string folder, string name) =>
                NumpyTensor.DecodeOwned(name, File.ReadAllBytes(Path.Combine(folder, name + ".npy")));
            var feeds = manifest.Inputs.Where(p => !p.Default).Select(p => Load(cases[i], p.Name)).ToArray();
            if (decoder && i % 2 == 1)
            {
                // Actually feed the preceding *distributed* result back into the next step.
                for (int j = 0; j < feeds.Length; j++)
                {
                    if (feeds[j].Name is "ids" or "mask") continue;
                    var carried = previous!["present" + feeds[j].Name.ToUpperInvariant()].AsTensor<float>();
                    feeds[j] = Input(feeds[j].Name, carried.ToArray(), carried.Dimensions.ToArray());
                }
            }

            peak = Math.Max(peak, admission.Verify(feeds, default));
            var stages = Compiler.Compile(graph, feeds, 1 << 28, 2);
            Assert.Equal(2, stages.Count);
            if (sample.StartsWith("guards-", StringComparison.Ordinal))
                CheckExportSlices(sample, admission, graph, feeds, stages);
            var results = Inference.Compare(admission.Executable, stages, feeds);
            foreach (var port in manifest.Outputs)
            {
                var truth = Load(Path.Combine(cases[i], "expected"), port.Name).AsTensor<float>();
                var actual = results[port.Name].AsTensor<float>();
                Assert.Equal(truth.Dimensions.ToArray(), actual.Dimensions.ToArray());
                for (int k = 0; k < truth.Length; k++)
                {
                    float error = MathF.Abs(actual.GetValue(k) - truth.GetValue(k));
                    maximum = Math.Max(maximum, error);
                    Assert.InRange(error, 0, (decoder ? 1e-6f : 1e-5f) + 2e-5f * MathF.Abs(truth.GetValue(k)));
                }
            }
            previous = results;
        }
        log.WriteLine($"{sample}, {count} concrete shapes, peak {peak} bytes, max absolute error {maximum:E4}.");
    }

    private static async Task<byte[]> StateGraphAsync(string root, byte[] graph, byte[] proof,
        CaptureManifest manifest, byte[] request)
    {
        var declaration = JsonNode.Parse(request)!.AsObject();
        Assert.True(declaration.Remove("source"));
        var call = LibraryCall.Parse(declaration.ToJsonString())!;
        Assert.True(call.UsesCache);
        return await ReferenceGraphAsync(root, graph, proof, manifest, captured => call.Verify(captured));
    }

    private static async Task<byte[]> ReferenceGraphAsync(string root, byte[] graph, byte[] proof,
        CaptureManifest manifest, Action<CaptureManifest> verify)
    {
        const int limit = 1 << 24;
        const string repository = "other/anonymous-program";
        var pin = manifest.Source.Revision!;
        using var hub = new HubClient(new RepositoryFixture(
            new RepositoryFixture.Snapshot(repository, pin, Path.Combine(root, "reference"))));
        var snapshot = await hub.SnapshotAsync(repository, pin, limit, default);
        var bound = OnnxCapture.Bind(snapshot, graph, proof, limit, default, (captured, _) => verify(captured));
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-Carried-");
        try
        {
            string file = Path.Combine(temp.FullName, "model.onnx");
            await File.WriteAllBytesAsync(file, bound);
            var merged = await OnnxPackage.PrepareAsync(hub, snapshot.BindGraph(bound), file, temp.FullName, limit, default);
            return await File.ReadAllBytesAsync(merged.Path);
        }
        finally { temp.Delete(true); }
    }
}
