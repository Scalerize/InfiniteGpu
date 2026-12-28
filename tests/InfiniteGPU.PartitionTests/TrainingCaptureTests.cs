using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Partitioning;
using Xunit;

namespace InfiniteGPU.PartitionTests;

public sealed class TrainingCaptureTests
{
    [BridgeParityTests.BridgeTheory]
    [InlineData("sgd-shared")]
    [InlineData("sgd-shared-scalar")]
    public void ThePreparedGraphAndTheRawTrainingFileExposeOnlyDatasetInputs(string sample)
    {
        var root = Path.Combine(Environment.GetEnvironmentVariable("INFINITEGPU_BRIDGE_FIXTURES")!, sample, "out");
        byte[] Read(string name) => File.ReadAllBytes(Path.Combine(root, name));
        var manifest = CaptureManifest.Verify(Read("manifest.json"), Read("model.onnx"));
        var (prepared, _) = OnnxTrainingCapture.Verify(Read("model.onnx"), Read("manifest.json"),
            Read("training.onnx"), Read("optimizer.onnx"), Read("initial.ckpt"), manifest.Source.Sha256, null, default);
        var raw = new OnnxParsingService().GetInputOutputNames(Path.Combine(root, "training.onnx"), training: true);
        Assert.Equal(prepared.Inputs.Select(p => p.Name), raw.Inputs.Select(p => p.Name));
        foreach (var signature in new[] { prepared, raw })
        {
            Assert.Equal(["bias", "gain", "context"], signature.Inputs.Where(p => p.Shared).Select(p => p.Name));
            Assert.Empty(signature.Inputs.Single(p => p.Name == "gain").Shape!);
            Assert.Equal([-1L, 4L], signature.Inputs.Single(p => p.Name == "x").Shape!);
        }
    }

    [BridgeParityTests.BridgeTheory]
    [InlineData("sgd-auto-text", "mse")]
    [InlineData("sgd-auto-vision", "crossEntropy")]
    [InlineData("sgd-auto-audio", "crossEntropy")]
    public async Task ClassificationHeadIsSelectedByTheSourceLibrary(string sample, string kind)
    {
        var root = Path.Combine(Environment.GetEnvironmentVariable("INFINITEGPU_BRIDGE_FIXTURES")!, sample);
        byte[] Read(string name) => File.ReadAllBytes(Path.Combine(root, "out", name));
        var manifest = CaptureManifest.Verify(Read("manifest.json"), Read("model.onnx"));
        var source = new HubTrainingSource("example/unseen-model", manifest.Source.Revision!, null, null);
        var goal = new TrainingObjective(kind, "logits", "labels", []);
        using var request = JsonDocument.Parse(source.Request(goal));
        Assert.Equal("auto", request.RootElement.GetProperty("source").GetProperty("task").GetString());
        using var hub = new HubClient(new RepositoryFixture(new RepositoryFixture.Snapshot(
            source.Model, source.Revision!, Path.Combine(root, "snapshot"))));
        const long limit = 1 << 20;
        var snapshot = await hub.SnapshotAsync(source.Model, source.Revision!, limit, default);
        await Assert.ThrowsAsync<InvalidDataException>(() => hub.ReadTrainingWeightsAsync(snapshot, 1, default));
        var files = await hub.ReadTrainingWeightsAsync(snapshot, limit, default);
        var (signature, verified) = OnnxTrainingCapture.Verify(Read("model.onnx"), Read("manifest.json"),
            Read("training.onnx"), Read("optimizer.onnx"), Read("initial.ckpt"), SnapshotIdentity.Complete(files), null, default);
        var managed = OnnxTrainingCapture.Assemble(new(Read("model.onnx"), Read("manifest.json")), limit, default);
        var artifacts = Assert.IsType<CapturedFiles>(managed.Files);
        var compiled = OnnxTrainingCapture.Verify(managed.Graph, managed.Manifest, artifacts.Training,
            artifacts.Optimizer, artifacts.Checkpoint, SnapshotIdentity.Complete(files), null, default);
        Assert.Equal(verified.TrainingArtifacts!.Parameters, compiled.Manifest.TrainingArtifacts!.Parameters);
        var selected = source.Validate(verified, goal);
        Assert.Contains(signature.Inputs, p => p.Name == selected.Target);
        Assert.Equal(new[] { "classifier.weight", "classifier.bias" }, selected.Parameters);
        Assert.Throws<InvalidDataException>(() => source.Validate(verified, goal with { Parameters = ["other"] }));
        Assert.Throws<InvalidDataException>(() => source.Validate(verified, goal with { Output = "other" }));
    }

    [BridgeParityTests.BridgeTheory]
    [InlineData("sgd-onnx-gradients", "mse", "prediction", "target")]
    [InlineData("sgd-onnx-classification", "crossEntropy", "logits", "labels")]
    [InlineData("sgd-onnx-scalar", "loss", "objective", null)]
    [InlineData("sgd-transformers", null, null, null)]
    [InlineData("sgd-gradients", null, null, null)]
    [InlineData("sgd-onnx-gradients-v3", "mse", "prediction", "target")]
    [InlineData("sgd-onnx-classification-v3", "crossEntropy", "logits", "labels")]
    [InlineData("sgd-onnx-scalar-v3", "loss", "objective", null)]
    [InlineData("sgd-transformers-v3", null, null, null)]
    [InlineData("sgd-gradients-v3", null, null, null)]
    public void DifferentiationIsBoundToOneSetOfArtifacts(string sample, string? kind, string? output, string? target)
    {
        var root = Path.Combine(Environment.GetEnvironmentVariable("INFINITEGPU_BRIDGE_FIXTURES")!, sample);
        byte[] Read(string name) => File.ReadAllBytes(Path.Combine(root, "out", name));
        var graph = Read("model.onnx");
        var proof = Read("manifest.json");
        var manifest = CaptureManifest.Verify(proof, graph);
        var training = Read("training.onnx");
        var optimizer = Read("optimizer.onnx");
        var state = Read("initial.ckpt");
        var digest = manifest.Source.Sha256;
        TrainingObjective? objective = null;
        if (kind != null)
        {
            var path = Path.Combine(root, "model.onnx");
            var source = File.ReadAllBytes(path);
            digest = Convert.ToHexStringLower(SHA256.HashData(source));
            var parser = new OnnxParsingService();
            Assert.Null(parser.GetInputOutputNames(path).Parameters);
            var signature = parser.GetInputOutputNames(path, selfContained: true, listParameters: true);
            Assert.Contains("W", signature.Parameters!);
            Assert.Contains("b", signature.Parameters!);
            objective = new(kind, output!, target, ["W", "b"]);
            using var request = JsonDocument.Parse(objective.Request(source, default));
            var spec = request.RootElement.GetProperty("training");
            Assert.Equal(kind != "loss", spec.TryGetProperty("objective", out _));
            Assert.Equal(kind == "loss", spec.TryGetProperty("loss", out _));
            Assert.False(spec.TryGetProperty("artifacts", out _));
            const int maximum = 16 << 20;
            var derivative = objective.Derive(source, objective.Request(source, default), maximum, default);
            var assembled = OnnxTrainingCapture.Assemble(new(derivative.Graph, derivative.Manifest), maximum, default);
            var generated = Assert.IsType<CapturedFiles>(assembled.Files);
            var managed = OnnxTrainingCapture.Verify(assembled.Graph, assembled.Manifest, generated.Training,
                generated.Optimizer, generated.Checkpoint, digest, objective, default);
            Assert.Throws<InvalidDataException>(() => OnnxTrainingCapture.Assemble(assembled, maximum, default));
            Assert.Throws<InvalidDataException>(() => OnnxTrainingCapture.Assemble(
                new(derivative.Graph, derivative.Manifest, Processor: request.RootElement), maximum, default));
            Assert.Equal(manifest.TrainingArtifacts!.Inputs.Select(i => i.Name),
                managed.Manifest.TrainingArtifacts!.Inputs.Select(i => i.Name));
            managed.Manifest.VerifyRequest(objective.Request(source, default));
            Assert.Throws<InvalidDataException>(() =>
                SgdCompiler.Compile(derivative.Graph, derivative.Manifest, derivative.Graph.Length - 1, default));
            var mismatch = objective with { Parameters = ["unknown"] };
            Assert.Throws<InvalidDataException>(() => mismatch.Request(source, default));
        }
        OnnxSignature Check() => OnnxTrainingCapture.Verify(graph, proof, training, optimizer, state,
            digest, objective, default).Signature;
        var verified = Check();
        Assert.Equal(manifest.TrainingArtifacts!.Inputs.Select(i => i.Name), verified.Inputs.Select(i => i.Name));
        Assert.Single(verified.Outputs);
        foreach (var file in new[] { training, optimizer, state })
        {
            file[^1] ^= 1;
            Assert.Throws<InvalidDataException>(() => Check());
            file[^1] ^= 1;
        }
        digest = new string('0', 64);
        Assert.Throws<InvalidDataException>(() => Check());
    }

    private sealed class Clock : TimeProvider
    {
        internal long Now;
        public override long GetTimestamp() => Now;
        public override long TimestampFrequency => 1;
    }

    [Fact]
    public void CacheHonorsTheSourceSessionRuntimeAndFreshLimits()
    {
        var time = new Clock();
        var cache = new CaptureCache(5, TimeSpan.FromSeconds(30), time);
        var snapshot = new CheckpointSnapshot(new("lab/a", "b/", null), "fixed", "mit", "test",
            [1, 2], [new("shard", "data", 10, [3, 4])]);
        string Key() => CaptureCache.Key(snapshot, "account", "runtime", [5]);
        var first = Key();
        cache.Remember(first, new([0, 1, 2]));
        Assert.Equal(3, cache.Find(Key(), 3)?.Graph.Length);
        Assert.Null(cache.Find(first, 2));
        Assert.Null(cache.Find(CaptureCache.Key(snapshot, "other", "runtime", [5]), 9));
        Assert.Null(cache.Find(CaptureCache.Key(snapshot, "account", "upgrade", [5]), 9));
        Assert.Null(cache.Find(CaptureCache.Key(snapshot, "account", "runtime", [6]), 9));
        Assert.Null(cache.Find(CaptureCache.Key(snapshot with { Revision = "branch" }, "account", "runtime", [5]), 9));
        snapshot.Shards[0].Header[1]++;
        Assert.Null(cache.Find(Key(), 3));
        time.Now++;
        cache.Remember(Key(), new([3, 4, 5]));
        Assert.Null(cache.Find(first, 3));
        Assert.NotNull(cache.Find(Key(), 3));
        time.Now += 30;
        Assert.Null(cache.Find(Key(), 3));
        cache.Remember(Key(), new([6], new Dictionary<string, long[]> { ["input_ids"] = [5] }));
        Assert.Null(cache.Find(Key(), 9));
        cache.Remember(Key(), new([7]));
        cache.Clear();
        Assert.Null(cache.Find(Key(), 9));
    }
}
