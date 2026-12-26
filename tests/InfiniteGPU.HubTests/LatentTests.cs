using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class LatentTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("latent-schema-");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MetadataAndWeightOwnershipSurvivePartitioning(bool packed)
    {
        LatentFixture.Write(_root.FullName, packed);
        var archive = new SafeTensorArchive(_root.FullName);
        var decoder = DecoderConfig.Read(_root.FullName, archive: archive);
        var shape = decoder.Shape;
        var latent = Assert.IsType<LatentAttentionGeometry>(shape.Latent);
        Assert.Equal("iisis", latent.Pattern);
        var loop = Assert.IsType<DecoderLoop>(latent.Loop);
        Assert.Equal(1, loop.Visits(new(0, 5)));
        Assert.Equal(new[] { 1, 3, 2, 3, 1 }, Enumerable.Range(0, 5).Select(i => loop.Visits(new(i, 1))));
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        Assert.Equal(shape, DecoderConfig.Parse(JsonSerializer.SerializeToUtf8Bytes(decoder, options)).Shape);
        var all = WeightLayout.ForStage(shape, new(0, 5), false).Select(w => w.Name).ToArray();
        var split = Enumerable.Range(0, 5).SelectMany(i => WeightLayout.ForStage(shape, new(i, 1), false))
            .Select(w => w.Name).ToArray();
        Assert.Equal(all.Order(), split.Order());
        Assert.Equal(all.Length, all.Distinct().Count());
        Assert.DoesNotContain(all, name => name.StartsWith(LatentFixture.Root + "layers.5.", StringComparison.Ordinal));
        Assert.Equal(packed, all.Any(n => n.EndsWith("_scale_inv", StringComparison.Ordinal)));
        Assert.Equal(4, WeightLayout.ForStage(shape, new(1, 1), false).Count(w => w.Name.StartsWith("loop_region_gate_")));
    }

    [Theory]
    [InlineData("gate")]
    [InlineData("scale")]
    [InlineData("index")]
    [InlineData("schedule")]
    [InlineData("region")]
    [InlineData("experts")]
    [InlineData("prediction")]
    public void RejectsIncompleteOrAmbiguousMetadata(string defect)
    {
        LatentFixture.Write(_root.FullName);
        var tensors = new SafeTensorArchive(_root.FullName).Tensors.ToList();
        var description = LatentFixture.Description();
        var text = description["text_config"]!;
        switch (defect)
        {
            case "gate": tensors.RemoveAll(t => t.Name == "loop_region_gate_1_1.bias"); break;
            case "scale": tensors.RemoveAll(t => t.Name.EndsWith("q_b_proj.weight_scale_inv")); break;
            case "index": tensors.RemoveAll(t => t.Name.EndsWith("indexer.wk.weight")); break;
            case "schedule": text["indexer_types"]![0] = "shared"; break;
            case "region": text["loop_layers"] = 4; break;
            case "experts": text["mlp_layer_types"]![2] = "dense"; break;
            case "prediction": text["num_nextn_predict_layers"] = 0; break;
        }
        var error = Record.Exception(() => TensorSchema.Bind(JsonSerializer.SerializeToElement(description), tensors));
        Assert.True(error is InvalidDataException or NotSupportedException, error?.ToString() ?? defect);
    }

    [Fact]
    public void LatentProjectionsAreIndependentOfLoopsAndIndexing()
    {
        var (description, tensors) = Classic();
        var result = TensorSchema.Bind(JsonSerializer.SerializeToElement(description), tensors);
        Assert.True(result.Program.Supports("text-generation"));
        var model = Assert.IsType<LatentAttentionGeometry>(result.Decoder!.Latent);
        Assert.Equal("fffff", model.Pattern);
        Assert.Null(model.Index);
        Assert.Null(model.Loop);
    }

    [Theory]
    [InlineData(.707, .707, 1.58962616512087)]
    [InlineData(1, 1, 1.87385420709263)]
    [InlineData(.5, 0, 1)]
    public void LatentYarnScalesOnlyTheIntendedChannels(double rotary, double common, double expected)
    {
        var (description, tensors) = Classic();
        description.Remove("rope_parameters");
        description["max_position_embeddings"] = 163840;
        description["rope_scaling"] = new JsonObject
        {
            ["type"] = "yarn", ["factor"] = 40, ["original_max_position_embeddings"] = 4096,
            ["beta_fast"] = 32, ["beta_slow"] = 1, ["mscale"] = rotary, ["mscale_all_dim"] = common
        };
        var bound = TensorSchema.Bind(JsonSerializer.SerializeToElement(description), tensors).Decoder!;
        var shape = bound.Shape;
        Assert.True(TensorSlice.Supports(shape));
        var scale = Assert.IsType<RotaryScaling>(shape.Scaling);
        Assert.Equal(expected, scale.QueryScale, 10);
        Assert.Equal(1 + .1 * rotary * Math.Log(40), scale.AttentionScale * Math.Sqrt(scale.QueryScale), 12);
        Assert.Equal(scale, new TensorSlice(0, 2, 0, 1, 0, 1, 0, 8).Local(shape).Scaling);
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        Assert.Equal(shape, DecoderConfig.Parse(JsonSerializer.SerializeToUtf8Bytes(bound, options)).Shape);
        description["rope_scaling"]!["mscale_all_dim"] = -1;
        Assert.Throws<InvalidDataException>(() => TensorSchema.Bind(JsonSerializer.SerializeToElement(description), tensors));
    }

    private (JsonObject Description, WeightSlice[] Tensors) Classic()
    {
        LatentFixture.Write(_root.FullName, packed: false);
        var description = LatentFixture.Description()["text_config"]!.AsObject();
        foreach (string field in description.Select(kv => kv.Key).ToArray())
            if (field.StartsWith("loop_") || field.StartsWith("index") || field == "layer_types") description.Remove(field);
        var tensors = new SafeTensorArchive(_root.FullName).Tensors.Where(t =>
            !t.Name.Contains(".indexer.") && !t.Name.StartsWith("loop_region_gate_")).Reverse().ToArray();
        return (description, tensors);
    }

    public void Dispose() => _root.Delete(true);
}
