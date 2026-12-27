using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Desktop.Services.Partitioning;
using Xunit;

namespace InfiniteGPU.PartitionTests;

public sealed class LibraryCallTests
{
    private const string Signature = """
        {"inputs":[{"name":"maps","dtype":"float32","shape":["n",3,12,16]},
                   {"name":"angle","dtype":"float32","shape":[]}],
         "dimensions":{"n":{"min":1,"max":32,"example":3}},
         "outputs":["prediction"],"outputPaths":{"prediction":"scores.0"},
         "constants":{"return_dict":true,"scale":0.5,"axes":null},"seed":3}
        """;

    [Fact]
    public void RebuildsTypedCallWithoutAnyExecutableOrFileOptions()
    {
        var call = LibraryCall.Parse(Signature)!;
        var model = Source(Signature);
        var goal = new TrainingObjective("mse", "prediction", "reference", ["network.1.weight"]);
        using var request = JsonDocument.Parse(model.Request(goal));
        var root = request.RootElement;
        Assert.Equal("n", root.GetProperty("inputs")[0].GetProperty("shape")[0].GetString());
        Assert.Equal(0, root.GetProperty("inputs")[1].GetProperty("shape").GetArrayLength());
        Assert.Equal(3, root.GetProperty("dimensions").GetProperty("n").GetProperty("example").GetInt32());
        Assert.Equal("prediction", root.GetProperty("training").GetProperty("objective").GetProperty("output").GetString());
        Assert.Equal("scores.0", root.GetProperty("outputPaths").GetProperty("prediction").GetString());
        Assert.Equal(0.5, root.GetProperty("constants").GetProperty("scale").GetDouble());
        Assert.Throws<InvalidDataException>(() => model.Request(goal with { Target = "maps" }));
        Assert.Throws<InvalidDataException>(() => call.CheckGoal(goal with { Output = "scores" }));
        Assert.Throws<InvalidDataException>(() => call.CheckGoal(goal with { Kind = "loss" }));
        Assert.Throws<InvalidDataException>(() => (model with { Frozen = null }).Request(goal));
    }

    [Theory]
    [InlineData("\"maps\"", "\"9bad\"")]
    [InlineData("\"maps\"", "\"angle\"")]
    [InlineData("\"float32\"", "\"not_a_dtype\"")]
    [InlineData("\"n\",3", "null,3")]
    [InlineData("\"n\",3", "\"unused\",3")]
    [InlineData("\"n\",3", "\"n\",-1")]
    [InlineData("\"n\",3", "\"n\",4294967296")]
    [InlineData("\"example\":3", "\"example\":33")]
    [InlineData("\"max\":32", "\"max\":1")]
    [InlineData("\"scores.0\"", "\"../scores\"")]
    [InlineData("\"return_dict\":true", "\"maps\":0")]
    [InlineData("\"return_dict\":true", "\"return_dict\":{}")]
    [InlineData("\"seed\":3", "\"source\":{\"kind\":\"module\"}")]
    [InlineData("\"seed\":3", "\"training\":{}")]
    [InlineData("\"seed\":3", "\"seed\":4,\"seed\":3")]
    [InlineData("\"name\":\"maps\"", "\"name\":\"maps\",\"file\":\"input.npy\"")]
    public void MalformedDeclarationsNeverReachTheWorker(string before, string after)
    {
        Assert.Contains(before, Signature);
        Assert.Throws<InvalidDataException>(() => LibraryCall.Parse(Signature.Replace(before, after)));
    }

    [BridgeParityTests.BridgeTheory]
    [InlineData("frozen-scalar")]
    [InlineData("frozen-explicit")]
    public async Task ReconcileTheExactInputsOfTheRealDerivative(string sample)
    {
        string root = Path.Combine(Environment.GetEnvironmentVariable("INFINITEGPU_BRIDGE_FIXTURES")!, sample);
        using var fixture = await FrozenFixture.OpenAsync(root);
        var data = fixture.Data;
        var proof = CaptureManifest.Verify(data.ManifestBytes, data.Graph);
        var original = File.ReadAllBytes(Path.Combine(root, "request.json"));
        proof.VerifyRequest(original);
        Assert.Throws<InvalidDataException>(() => proof.VerifyRequest([.. original, 32]));
        bool scalar = sample == "frozen-scalar";
        var declaration = JsonNode.Parse(original)!.AsObject();
        declaration.Remove("source");
        declaration.Remove("training");
        var model = Source(scalar ? declaration.ToJsonString() : null) with { Revision = proof.Source.Revision };
        var goal = new TrainingObjective(scalar ? "loss" : "mse", scalar ? "loss" : "logits",
            scalar ? null : "labels", ["classifier.weight"]);
        using var request = JsonDocument.Parse(model.Request(goal, fixture.Snapshot));
        Assert.Equal(scalar, request.RootElement.GetProperty("training").TryGetProperty("loss", out _));
        Assert.Equal(goal.Parameters, model.Validate(proof, goal).Parameters);
        Assert.Throws<InvalidDataException>(() => model.Validate(proof, goal with { Output = "swapped" }));
        if (scalar)
        {
            declaration["inputs"]![0]!["dtype"] = "int32";
            var changed = model with { Call = declaration.ToJsonString() };
            Assert.Throws<InvalidDataException>(() => changed.Validate(proof, goal));
        }
    }

    private static HubTrainingSource Source(string? call) =>
        new("offline-tests/unknown", new string('a', 40), null, null, Frozen: "explicit", Call: call);
}
