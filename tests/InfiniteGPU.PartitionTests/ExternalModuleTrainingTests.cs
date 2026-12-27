using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Desktop.Services.Partitioning;
using Xunit;

namespace InfiniteGPU.PartitionTests;

public sealed class ExternalModuleTrainingTests
{
    [BridgeParityTests.BridgeTheory]
    [InlineData("frozen-module", "loss")]
    [InlineData("frozen-module-mse", "mse")]
    public async Task TheReviewedModuleCanUpdateOnlyItsNamedParameters(string name, string loss)
    {
        string root = Path.Combine(Environment.GetEnvironmentVariable("INFINITEGPU_BRIDGE_FIXTURES")!, name);
        using var fixture = await FrozenFixture.OpenAsync(root);
        var files = new[] { "request.json", "model.py" }.Select(file => Path.Combine(root, "author", file)).ToArray();
        Task<LocalModuleBundle> Read(bool mutate = false, string? altered = null) =>
            LocalModuleBundle.ReadAsync(files, false, async (path, _, ct) =>
            {
                byte[] bytes = await File.ReadAllBytesAsync(path, ct);
                if (Path.GetFileName(path) == "model.py") return mutate ? [.. bytes, 10] : bytes;
                if (altered == null) return bytes;
                var request = JsonNode.Parse(bytes)!;
                switch (altered)
                {
                    case "file":
                        request["source"]!["externalWeights"] = new JsonArray();
                        break;
                    case "implicit":
                        request["training"]!["frozen"]!["selection"] = "automatic";
                        break;
                    case "parameter":
                        request["training"]!["parameters"]![1] = "readout.weight";
                        break;
                }
                return System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(request);
            }, default, prepareTraining: true);
        var original = await Read();
        Assert.True(original.RequiresCheckpoint);
        var linked = original.WithExternalState(fixture.Snapshot);
        Assert.Equal(original.SourceSha256, linked.SourceSha256);
        Assert.NotEqual(original.RequestSha256, linked.RequestSha256);
        Assert.NotEqual(original.Identity(), linked.Identity());
        var changed = await Read(mutate: true);
        Assert.Throws<InvalidDataException>(() => changed.WithExternalState(fixture.Snapshot));
        var injected = await Read(altered: "file");
        Assert.Throws<InvalidDataException>(() => injected.WithExternalState(fixture.Snapshot));
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(altered: "implicit"));
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(altered: "parameter"));

        var source = await File.ReadAllBytesAsync(Path.Combine(root, "request.json"));
        var proof = CaptureManifest.Verify(fixture.Data.ManifestBytes, fixture.Data.Graph);
        proof.VerifyRequest(source);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(source), JsonNode.Parse(linked.RequestBytes)));
        // The reference writer may use different whitespace. Bind the identical JSON object to the desktop encoding.
        var desktop = proof with { RequestSha256 = linked.RequestSha256 };
        var goal = linked.TrainingObjective(desktop, fixture.Snapshot);
        Assert.Equal(loss, goal.Kind);
        Assert.Equal(loss == "loss" ? null : "labels", goal.Target);
        Assert.Equal(new[] { "readout.weight", "readout.bias" }, goal.Parameters);
        Assert.Throws<InvalidDataException>(() => original.TrainingObjective(desktop, fixture.Snapshot));
        Assert.Throws<InvalidDataException>(() => linked.TrainingObjective(desktop));
        Assert.Throws<InvalidDataException>(() => linked.TrainingObjective(desktop with
        {
            Source = desktop.Source with { Revision = new string('8', 40) }
        }, fixture.Snapshot));
    }
}
