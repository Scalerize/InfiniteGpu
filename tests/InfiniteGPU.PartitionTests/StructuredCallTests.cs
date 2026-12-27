using System.Text.Json.Nodes;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Desktop.Services.Partitioning;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class StructuredCallTests
{
    private const string Tree = """
        {"inputs":[{"name":"x","shape":["n",3],"dtype":"float32"},
                   {"name":"y","shape":["m",3],"dtype":"float32"}],
         "dimensions":{"n":{"min":1,"max":128,"example":3},"m":{"min":3,"max":257,"example":7}},
         "inputTree":{"data":{"dict":{"states":"x","inputs":{"tuple":["y"]}}}},
         "constants":{"alpha":1},"relations":{"m":{"base":"n","scale":2,"offset":1}},"outputs":["score"]}
        """;

    private const string Decoder = """
        {"inputs":[{"name":"ids","shape":["b",1],"dtype":"int64"},
                   {"name":"mask","shape":["b","context"],"dtype":"int64"},
                   {"name":"k","shape":["b",2,"past",4],"dtype":"float32"},
                   {"name":"v","shape":["b",2,"past",4],"dtype":"float32"}],
         "dimensions":{"b":{"min":1,"max":2},"past":{"min":1,"max":15},"context":{"min":2,"max":16}},
         "inputTree":{"input_ids":"ids","attention_mask":"mask",
           "past_key_values":{"cache":{"kind":"dynamic","layers":[["k","v"]]}}},
         "constants":{"use_cache":true},"relations":{"context":{"base":"past","scale":1,"offset":1}},
         "outputs":["logits","nextK","nextV"],
         "outputPaths":{"nextK":"past_key_values.0.0","nextV":"past_key_values.0.1"}}
        """;

    [Fact]
    public void RebuildsArgumentsWithoutExposingAPythonConstructor()
    {
        var declaration = JsonNode.Parse(Tree)!.AsObject();
        var call = LibraryCall.Parse(Tree)!;
        Assert.False(call.UsesCache);
        var request = JsonNode.Parse(LibrarySource.Request(new { kind = "transformers" }, call))!;
        Assert.True(JsonNode.DeepEquals(declaration["inputTree"], request["inputTree"]));
        Assert.True(JsonNode.DeepEquals(declaration["relations"], request["relations"]));
        JsonNode node = JsonValue.Create("x")!;
        for (int i = 0; i < 7; i++) node = new JsonObject { ["list"] = new JsonArray(node) };
        declaration["inputTree"] = new JsonArray(node, "y");
        declaration["positional"] = true;
        Assert.NotNull(LibraryCall.Parse(declaration.ToJsonString()));
        declaration["inputTree"] = new JsonArray(new JsonObject { ["tuple"] = new JsonArray(node.DeepClone()) }, "y");
        Assert.Throws<InvalidDataException>(() => LibraryCall.Parse(declaration.ToJsonString()));
    }

    [Theory]
    [InlineData("\"tuple\":[\"y\"]", "\"tuple\":[\"x\",\"y\"]")]
    [InlineData("\"tuple\":[\"y\"]", "\"tuple\":[\"unknown\"]")]
    [InlineData("\"tuple\":[\"y\"]", "\"tuple\":[]")]
    [InlineData("\"tuple\"", "\"create\"")]
    [InlineData("\"alpha\"", "\"data\"")]
    [InlineData("\"base\":\"n\"", "\"base\":\"m\"")]
    [InlineData("\"scale\":2", "\"scale\":-2")]
    [InlineData("\"offset\":1", "\"offset\":0")]
    [InlineData("\"max\":257", "\"max\":256")]
    [InlineData("\"example\":7", "\"example\":8")]
    [InlineData("\"offset\":1", "\"offset\":1,\"method\":\"apply\"")]
    [InlineData("\"scale\":2,", "")]
    [InlineData("\"relations\":{", "\"relations\":{\"n\":{\"base\":\"m\",\"scale\":1,\"offset\":0},")]
    public void InvalidCallIsRejectedBeforeExport(string before, string after)
    {
        Assert.Contains(before, Tree);
        Assert.Throws<InvalidDataException>(() => LibraryCall.Parse(Tree.Replace(before, after)));
    }

    [Theory]
    [InlineData("\"dynamic\"", "\"static\"")]
    [InlineData("\"use_cache\":true", "\"use_cache\":false")]
    [InlineData("\"v\"]]", "\"k\"]]")]
    [InlineData("\"past_key_values.0.1\"", "\"past_key_values.0.0\"")]
    [InlineData("\"b\",1]", "\"b\",2]")]
    [InlineData("\"v\",\"shape\":[\"b\",2", "\"v\",\"shape\":[\"b\",1")]
    [InlineData("\"mask\",\"shape\":[\"b\",\"context\"],\"dtype\":\"int64\"",
                "\"mask\",\"shape\":[\"b\",\"context\"],\"dtype\":\"float32\"")]
    public void CheckCompleteDecoderState(string before, string after)
    {
        Assert.Contains(before, Decoder);
        Assert.Throws<InvalidDataException>(() => LibraryCall.Parse(Decoder.Replace(before, after)));
    }

    private static CaptureManifest Manifest(LibraryCall call, CapturePort[] outputs) =>
        new(1, "onnx", "inference", new("transformers", new string('b', 64), null),
            call.Inputs.Select(p => new CapturePort(p.Name, "input", p.Dtype, p.Shape)).ToArray(), outputs,
            call.Limits()!, new("model.onnx", 1, new string('a', 64), 18, 10)) { Relations = call.Relations };

    [Fact]
    public void VerifyDecoderStateAndRelationsAgainstTheReviewedCall()
    {
        var call = LibraryCall.Parse(Decoder)!;
        Assert.True(call.UsesCache);
        var next = new Axis[] { new("b"), new(2), new("context"), new(4) };
        var manifest = Manifest(call, [new("logits", "output", "float32", [new("b"), new(1), new(32)]),
            new("nextK", "output", "float32", next), new("nextV", "output", "float32", next)]);
        call.Verify(manifest);
        Assert.Throws<InvalidDataException>(() => call.CheckGoal(new("loss", "logits", null, [])));
        Assert.Throws<InvalidDataException>(() => call.Verify(manifest with { Relations = null }));
        next[2] = new("past");
        Assert.Throws<InvalidDataException>(() => call.Verify(manifest));
    }

    [Fact]
    public void StaticCacheUsesTheFullCapacityOnBothSides()
    {
        var source = JsonNode.Parse(Decoder)!.AsObject();
        source["inputTree"]!["past_key_values"]!["cache"]!["kind"] = "static";
        source.Remove("relations");
        source["dimensions"]!.AsObject().Remove("past");
        foreach (var i in new[] { 2, 3 }) source["inputs"]![i]!["shape"]![2] = 16;
        var call = LibraryCall.Parse(source.ToJsonString())!;
        Assert.True(call.UsesCache);
        foreach (var i in new[] { 2, 3 }) source["inputs"]![i]!["shape"]![2] = 15;
        Assert.Throws<InvalidDataException>(() => LibraryCall.Parse(source.ToJsonString()));
    }

    [Fact]
    public void RejectImpossibleShapesIncludingStagesWithOnlyADerivedAxis()
    {
        var call = LibraryCall.Parse(Tree)!;
        var proof = Manifest(call, [new("score", "output", "float32", [new("n"), new(3)])]);
        var model = Model("related");
        var graph = model.Graph;
        graph.Input.Add(Tensor("x", 1, "n", 3));
        graph.Input.Add(Tensor("y", 1, "m", 3));
        graph.Output.Add(Tensor("score", 1, "n", 3));
        graph.Output.Add(Tensor("history", 1, "m", 3));
        graph.Node.Add(Op("Relu", ["x"], "score"));
        graph.Node.Add(Op("Relu", ["y"], "history"));
        OnnxConstraints.Attach(model, proof);
        Assert.Throws<InvalidDataException>(() => OnnxConstraints.Attach(model, proof));
        var input = new[] { Input("x", new float[9], 3, 3), Input("y", new float[21], 7, 3) };
        var bytes = model.ToByteArray();
        var stages = Compiler.Compile(bytes, input, 1 << 20, 2);
        Assert.All(stages, stage => Assert.Contains(Parser.Deserialize(stage.ModelBytes).MetadataProps,
            p => p.Key == OnnxConstraints.RelationsKey));
        Inference.Compare(bytes, stages, input);
        var forward = new Dictionary<string, long> { ["n"] = 4 };
        OnnxConstraints.CheckDimensions(model, forward);
        Assert.Equal(9, forward["m"]);
        var inverse = new Dictionary<string, long> { ["m"] = 15 };
        OnnxConstraints.CheckDimensions(model, inverse);
        Assert.Equal(7, inverse["n"]);
        Assert.Throws<ArgumentException>(() => OnnxConstraints.CheckDimensions(model, new() { ["m"] = 14 }));
        input[1] = Input("y", new float[15], 5, 3);
        Assert.Throws<ArgumentException>(() => Compiler.Compile(bytes, input, 1 << 20));
        var admission = new ExecutionAdmission(bytes, 1 << 20, 1 << 20, default);
        Assert.Throws<ArgumentException>(() => admission.Verify(input, default));
        model.MetadataProps.Add(model.MetadataProps.Single(p => p.Key == OnnxConstraints.RelationsKey).Clone());
        Assert.Throws<InvalidDataException>(() => OnnxConstraints.CheckDimensions(model, inverse));
    }
}
