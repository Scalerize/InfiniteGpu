using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Desktop.Services.Partitioning;
using InfiniteGPU.TrainingTests;
using Xunit;

namespace InfiniteGPU.PartitionTests;

public sealed partial class SgdMicroBatchTests
{
    private const string PublicTrainingRoot = "INFINITEGPU_PUBLIC_TRAINING";
    private const string PublicPairRoot = "INFINITEGPU_PUBLIC_PAIR";

    private sealed class PublicTrainingFactAttribute : FactAttribute
    {
        public PublicTrainingFactAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(PublicTrainingRoot)))
                Skip = "Create the offline checkpoint fixture with tools/model_bridge/tests/public_training.py.";
        }
    }

    [PublicTrainingFact]
    public async Task PublicCheckpointHeadKeepsPyTorchGradientsAfterRepartition()
    {
        var root = Environment.GetEnvironmentVariable(PublicTrainingRoot)!;
        var original = Environment.GetEnvironmentVariable(PublicPairRoot) ??
            throw new InvalidDataException($"Set {PublicPairRoot} to the original public_pair.py folder.");
        var folder = Path.Combine(root, "snapshot");
        var weights = ReadPinned(original, "model.safetensors", 520212,
            "965f02b6a7e5520fc12f710e4e3b6132f697f1c8f648819553c5ade86752d2de");
        var config = ReadPinned(original, "config.json", 548,
            "54f9f0001ec62b6a53072a7c9d1b630e346ae51fca14a5799e54f0d918281872");
        var checkpoint = new SafeTensorArchive(original);

        // This local task view has its own identity. The public file contains
        // several other heads that are not inputs to sequence classification.
        var data = new SgdFixture(root);
        var digest = CaptureManifest.Verify(data.ManifestBytes, data.Graph).Source.Sha256;
        var source = new HubTrainingSource("offline-tests/scoped-bert", digest[..40],
            "text-classification", "BertForSequenceClassification");
        var goal = new TrainingObjective("crossEntropy", "logits", "labels", []);
        var request = source.Request(goal);
        Assert.Equal(request, File.ReadAllBytes(Path.Combine(root, "request.json")));
        using var hub = new HubClient(new RepositoryFixture(new RepositoryFixture.Snapshot(
            source.Model, source.Revision!, folder)));
        const long limit = 1 << 20;
        var snapshot = await hub.SnapshotAsync(source.Model, source.Revision!, limit, default);
        var files = await hub.ReadTrainingWeightsAsync(snapshot, limit, default);
        Assert.Equal(config, files["config.json"]);
        var view = new SafeTensorArchive(folder);
        Assert.Equal(89, view.Tensors.Count);
        Assert.True(checkpoint.Tensors.Count > view.Tensors.Count);
        foreach (var retained in view.Tensors)
        {
            var stored = checkpoint.Resolve(retained.Name);
            Assert.Equal("F32", stored.DType);
            Assert.Equal(stored.DType, retained.DType);
            Assert.Equal(stored.Dimensions, retained.Dimensions);
            Assert.True(Payload(weights, stored).SequenceEqual(Payload(files["model.safetensors"], retained)),
                retained.Name);
        }

        var (signature, verified) = OnnxTrainingCapture.Verify(data.Graph, data.ManifestBytes, data.Training,
            data.Optimizer, data.Initial, SnapshotIdentity.Complete(files), null, default);
        verified.VerifyRequest(request);
        var head = source.Validate(verified, goal);
        Assert.Equal(new[] { "classifier.weight", "classifier.bias" }, head.Parameters);
        Assert.Contains(signature.Inputs, port => port.Name == head.Target);
        foreach (var binding in verified.TrainingArtifacts!.Parameters)
        {
            var parameter = data.Parameters.Single(p => p.Name == binding.Name);
            var stored = checkpoint.Resolve(binding.Parameter);
            Assert.Equal(stored.Dimensions, parameter.Shape.Select(n => (long)n));
            Assert.True(Payload(weights, stored).SequenceEqual(MemoryMarshal.AsBytes(parameter.Values.AsSpan())),
                binding.Parameter);
        }
        var initial = data.Parameters.SelectMany(p => p.Values).ToArray();
        Assert.Equal(66, initial.Length);
        Assert.Equal(4, data.Reference.Length);
        var previous = initial;
        foreach (var step in data.Reference)
        {
            Assert.Equal(previous, step.Before);
            Assert.True(double.IsFinite(step.Loss) && step.Loss > 0);
            Assert.Equal(initial.Length, step.Gradients.Length);
            Assert.Equal(initial.Length, step.After.Length);
            Assert.All(step.Gradients, g => Assert.True(float.IsFinite(g)));
            Assert.Contains(step.Gradients, g => g != 0);
            Assert.False(step.Before.SequenceEqual(step.After));
            previous = step.After;
        }

        // Reuse the production plans, contribution merge and portable resume
        // records. The TrainingTests --sgd-plan runner uses the same fixture
        // to exercise the separate worker owning the actual optimizer.
        await CheckRepartitionAsync(data, null, "public-classifier");
        log.WriteLine($"Verified {view.Tensors.Count} tensors, {initial.Length} mutable values, snapshot={digest}.");
    }

    private static byte[] ReadPinned(string root, string name, int size, string digest)
    {
        var file = new FileInfo(Path.Combine(root, name));
        Assert.Equal((long)size, file.Length);
        var bytes = File.ReadAllBytes(file.FullName);
        Assert.Equal(digest, Digest(bytes).ToLowerInvariant());
        return bytes;
    }

    private static ReadOnlySpan<byte> Payload(byte[] bytes, WeightSlice tensor) =>
        bytes.AsSpan(checked((int)tensor.Offset), checked((int)tensor.Length));
}
