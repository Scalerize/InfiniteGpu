using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Vision;
using static TorchSharp.torch;

internal static partial class AxialImageChecks
{
    // Public checkpoints may include paired input, full feature map, pooled vector and logits.
    // Feed the reference tensor at the stem to isolate operator accuracy from image resampling.
    private static async Task PublishedAsync(DirectoryInfo work, string snapshot, string tensors, CancellationToken ct)
    {
        using var hub = new HubClient(new RepositoryFixture(snapshot));
        var policy = new HubReadPolicy();
        var catalog = (await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct, policy)).ForCatalog();
        policy = policy.ForWorker(catalog.CheckpointHeaders());
        var bundle = await hub.InspectAsync(catalog.Repository, catalog.Revision, ct, policy);
        var network = bundle.Network ?? throw new InvalidDataException("Missing image network.");
        var residual = network.ResidualImage ?? throw new InvalidDataException("Missing residual tower.");
        string directory = work.CreateSubdirectory("model").FullName;
        await hub.MaterializeAsync(bundle, new(0, network.Blocks), policy, directory, ct);
        var limits = new PipelineRuntimeLimits();
        var job = new PipelineJob(bundle.Repository, bundle.Revision, "image-classification", bundle.Bytes, [], [], 1,
            PipelineBundle.Runtime, limits);
        using var scope = NewDisposeScope();
        using var inference = inference_mode();
        using var reference = new ModelWeights(new SafeTensorArchive(tensors), ct);
        using var weights = new ModelWeights(new SafeTensorArchive(directory), ct);
        var stage = new StageContext(work.FullName, directory, weights, new(job, []), limits, ct);
        var config = Configuration.Read<ResidualConfiguration>(directory);
        var layers = new ResidualBlocks(stage, residual.Prefix, config.HiddenAct, false);
        var hidden = layers.Stem(reference["input"]);
        foreach (var unit in residual.Units) hidden = layers.Block(hidden, unit, residual.Bottleneck, residual.StrideFirst);
        var pooled = hidden.mean([2, 3]);
        var logits = weights.Linear(pooled, "classifier.1");
        Check(hidden, "features");
        Check(pooled, "pre_logits");
        Check(logits, "output");
        Require(logits.argmax(-1).eq(reference["output"].argmax(-1)).all().item<bool>(), "The predicted class changed.");

        void Check(Tensor actual, string key)
        {
            var expected = reference[key];
            Require(actual.shape.AsSpan().SequenceEqual(expected.shape), "Wrong published feature shape.");
            var delta = (actual - expected).abs();
            float max = delta.max().item<float>();
            double rms = Math.Sqrt(delta.square().mean().item<float>());
            Console.WriteLine($"Reference {key}, {actual.numel()} values, max={max:E5}, RMS={rms:E5}.");
            Require(max <= 5e-4f && rms <= 5e-5, "Reference mismatch.");
        }
    }
}
