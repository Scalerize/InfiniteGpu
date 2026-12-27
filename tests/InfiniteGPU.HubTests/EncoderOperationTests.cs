using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class EncoderOperationTests
{
    private const string Token = "token-classification", Text = "text-classification", Nli = "zero-shot-classification";
    private const string Features = "feature-extraction";
    private static readonly string Revision = new('a', 40);

    private static JsonObject Description(string? architecture = null) => new()
    {
        ["model_type"] = "custom_encoder", ["num_attention_heads"] = 2,
        ["architectures"] = architecture == null ? null : new JsonArray(architecture)
    };

    private static PipelineBundle Inspect(JsonObject config, List<WeightSlice>? tensors = null)
    {
        var binding = TensorSchema.Bind(JsonSerializer.SerializeToElement(config), tensors ?? Weights());
        return new PipelineBundle("fixture/renamed", Revision, binding.Program.Tasks[0],
            binding.Program.Implementation, "", []) { Network = binding.Network, Program = binding.Program };
    }

    [Theory]
    [InlineData("AcmeForSequenceClassification", Text, Token)]
    [InlineData("UnseenForTokenClassification", Token, Text)]
    public void SameProjectionUsesDeclaredOutputGranularity(string architecture, string selected, string other)
    {
        var model = Inspect(Description(architecture)).ForCatalog();
        Assert.Equal(selected, model.Program!.Tasks[0]);
        Assert.Contains(Features, model.Program.Tasks);
        Assert.DoesNotContain(other, model.Program.Tasks);
        Assert.DoesNotContain(Nli, model.Program.Tasks);
        Assert.False(model.Supports(other));
        Assert.False(model.ForOperation(other).Supports(other));
        Assert.True(model.ForSavedOperation(other, Revision).Supports(other));
        Assert.True(model.ForAssignment(other, 1, null, PipelineBundle.Runtime).Supports(other));
        Assert.False(model.Supports(other));
        Assert.Throws<InvalidDataException>(() => model.ForSavedOperation(other, new string('b', 40)));
    }

    [Fact]
    public void AnUndeclaredLinearHeadDoesNotPickEitherClassifierOrAssumeEntailment()
    {
        var model = Inspect(Description());
        Assert.Equal(Features, model.Program!.Tasks[0]);
        Assert.True(model.Supports(Text));
        Assert.True(model.Supports(Token));
        Assert.False(model.Supports(Nli));
        Assert.True(model.ForOperation(Features).Supports(Features));
        Assert.False(model.ForAssignment(Nli, 1, null).Supports(Nli));
        Assert.True(model.ForAssignment(Nli, 1, null, PipelineBundle.Runtime).Supports(Nli));
    }

    [Theory]
    [InlineData("weights.pth", "pytorch_model.bin", 4_294_967_296L, true)]
    [InlineData("pytorch_model.bin", "pytorch_model.bin", 4_294_967_295L, false)]
    [InlineData("encoder.pt", "text_encoder.model-00001-of-00001.bin", 9_000_000_000L, true)]
    [InlineData("model.safetensors", "model.safetensors", 9_000_000_000L, false)]
    public void Zip64ReaderRequirementFollowsTheSelectedFilesAcrossAllOperations(
        string remote, string canonical, long bytes, bool wide)
    {
        var config = Description("AcmeForSequenceClassification");
        config["label2id"] = JsonNode.Parse("""{"ENTAILMENT":0,"NEUTRAL":2,"CONTRADICTION":1}""");
        var model = Inspect(config) with
        {
            // A second file can push the total over 4 GiB without any single wide archive.
            Files = [new(remote, canonical, bytes, null), new("other.pt", "component.model-00001-of-00001.bin", 2048, null)]
        };
        var catalog = model.ForCatalog();
        Assert.False(catalog.ComponentProgram);
        Assert.Equal(wide, catalog.RequiresComponentRuntime);
        Assert.Equal(model.CacheKey, catalog.CacheKey);
        string runtime = wide ? PipelineBundle.ComponentRuntime : PipelineBundle.Runtime;
        foreach (var task in new[] { Text, Features })
        {
            Assert.Equal(runtime, model.ForOperation(task).RequiredRuntime);
            Assert.Equal(runtime, catalog.ForSavedOperation(task, Revision).RequiredRuntime);
            var replay = catalog.ForAssignment(task, 1, null, runtime);
            Assert.Equal(model.CacheKey, replay.CacheKey);
            Assert.True(replay.SupportsAssignment(task, runtime));
            Assert.Equal(!wide, replay.SupportsAssignment(task, PipelineBundle.Runtime));
        }
        // A task-specific historical V1 replay cannot downgrade the storage reader.
        Assert.Equal(PipelineBundle.ComponentRuntime, catalog.ForOperation(Nli).RequiredRuntime);
        Assert.Equal(!wide, catalog.ForAssignment(Nli, 1, null, PipelineBundle.Runtime)
            .SupportsAssignment(Nli, PipelineBundle.Runtime));
    }

    [Theory]
    [InlineData(false, PipelineBundle.Runtime)]
    [InlineData(true, PipelineBundle.ComponentRuntime)]
    public void TheSelectedLabelDictionaryControlsOnlyItsOwnOperation(bool inverse, string runtime)
    {
        var config = Description("UnseenForSequenceClassification");
        if (inverse) config["label2id"] = JsonNode.Parse("""{"ENTAILMENT":0,"NEUTRAL":2,"CONTRADICTION":1}""");
        else config["id2label"] = JsonNode.Parse("""{"0":"ENTAILMENT","1":"CONTRADICTION","2":"NEUTRAL"}""");
        var model = Inspect(config).ForCatalog();
        Assert.True(model.Supports(Nli));
        Assert.Equal(runtime, model.ForOperation(Nli).RequiredRuntime);
        Assert.Equal(runtime, model.ForAssignment(Nli, 1, null, runtime).RequiredRuntime);
        Assert.Equal(PipelineBundle.Runtime, model.ForAssignment(Nli, 1, null, PipelineBundle.Runtime).RequiredRuntime);
        Assert.Equal(PipelineBundle.Runtime, model.ForOperation(Text).RequiredRuntime);
        Assert.Equal(model.CacheKey, model.ForOperation(Nli).CacheKey);
    }

    [Theory]
    [InlineData("""{"0":"entailment","1":"entails","2":"contradiction"}""", null)]
    [InlineData("""{"0":"entailment","1":"unrelated","2":"neutral"}""", null)]
    [InlineData("""{"0":"entailment","1":"contradiction","2":"neutral"}""", """{"contradiction":2,"neutral":1}""")]
    [InlineData("""{"0":"LABEL_0","1":"LABEL_1","2":"LABEL_2"}""", null)]
    public void ConflictingOrUnidentifiedRolesAllowOnlyOrdinaryClassification(string labels, string? inverse)
    {
        var config = Description("AcmeForSequenceClassification");
        config["id2label"] = JsonNode.Parse(labels);
        if (inverse != null) config["label2id"] = JsonNode.Parse(inverse);
        var model = Inspect(config);
        Assert.True(model.Supports(Text));
        Assert.False(model.Supports(Nli));
    }

    [Theory]
    [InlineData("hidden_act")]
    [InlineData("activation")]
    public void UnknownEncoderActivationProvidesAnImportDiagnostic(string key)
    {
        var config = Description();
        config[key] = "external_python";
        var error = Assert.Throws<NotSupportedException>(() => Inspect(config));
        Assert.Equal(TensorProgram.UnsupportedActivation, error.Message);
    }

    [Theory]
    [InlineData("hidden_act", "[]")]
    [InlineData("position_embedding_type", "\"rotary\"")]
    [InlineData("sentence_pooling", "\"first\"")]
    [InlineData("layer_norm_eps", "-1")]
    [InlineData("num_labels", "\"3\"")]
    public void UnimplementedOrMalformedSettingsFailDuringInspection(string key, string json)
    {
        var config = Description();
        config[key] = JsonNode.Parse(json);
        Assert.Throws<NotSupportedException>(() => Inspect(config));
    }

    [Fact]
    public void InvalidIndicesAndUnsupportedHeadStructuresFailBeforeAdmission()
    {
        var config = Description();
        config["id2label"] = JsonNode.Parse("""{"0":"ENTAILMENT","3":"CONTRADICTION"}""");
        Assert.Throws<NotSupportedException>(() => Inspect(config));
        config.Remove("id2label");
        var tensors = Weights();
        tensors.Add(Weight("classifier.out_proj.weight", 3, 8));
        Assert.Throws<NotSupportedException>(() => Inspect(config, tensors));
        tensors.RemoveAt(tensors.Count - 1);
        tensors.Add(Weight("lm_head.dense.weight", 8, 8));
        Assert.Throws<NotSupportedException>(() => Inspect(config, tensors));
        tensors.Add(Weight("lm_head.layer_norm.weight", 8));
        Assert.True(Inspect(config, tensors).Supports("fill-mask"));
        config["tie_word_embeddings"] = false;
        Assert.Throws<NotSupportedException>(() => Inspect(config, tensors));
    }

    [Theory]
    [InlineData("embeddings.LayerNorm.weight")]
    [InlineData("encoder.layer.0.attention.output.dense.weight")]
    [InlineData("encoder.layer.0.output.dense.weight")]
    [InlineData("encoder.layer.0.output.LayerNorm.weight")]
    public void AnIncompleteEncoderDoesNotAdvertiseFeatureOrLabelTasks(string removed)
    {
        var tensors = Weights();
        Assert.Equal(1, tensors.RemoveAll(t => t.Name == removed));
        Assert.Throws<NotSupportedException>(() => Inspect(Description(), tensors));
    }

    [Theory]
    [InlineData("dim", 8)]
    [InlineData("n_heads", 2)]
    [InlineData("n_layers", 1)]
    public void CompetingEncoderAliasesMustMatchThePlan(string field, int value)
    {
        var config = Description();
        config[field] = value;
        Assert.True(Inspect(config).Supports(Features));
        config[field] = value + 1;
        Assert.Throws<NotSupportedException>(() => Inspect(config));
    }

    [Fact]
    public void AOneRowSegmentTableRequiresNewReadersOnlyForPairsWithoutAnExplicitTypeCount()
    {
        var config = Description("AcmeForSequenceClassification");
        config["id2label"] = JsonNode.Parse("""{"0":"entailment","1":"contradiction","2":"neutral"}""");
        var tensors = Weights();
        tensors.Add(Weight("embeddings.token_type_embeddings.weight", 1, 8));
        var model = Inspect(config, tensors).ForCatalog();
        Assert.Equal(PipelineBundle.ComponentRuntime, model.ForOperation(Nli).RequiredRuntime);
        Assert.Equal(PipelineBundle.Runtime, model.ForOperation(Text).RequiredRuntime);
        Assert.Equal(PipelineBundle.Runtime, model.ForOperation("sentence-similarity").RequiredRuntime);
        config["type_vocab_size"] = 1;
        Assert.Equal(PipelineBundle.Runtime, Inspect(config, tensors).ForOperation(Nli).RequiredRuntime);
        config["type_vocab_size"] = 2;
        Assert.Throws<NotSupportedException>(() => Inspect(config, tensors));
    }

    [Fact]
    public void AOneRowSegmentTableAlsoProtectsExplicitPairScoring()
    {
        var config = Description();
        config["pair_score"] = true;
        var tensors = Weights();
        tensors.RemoveAll(t => t.Name == "classifier.weight");
        tensors.Add(Weight("classifier.weight", 1, 8));
        tensors.Add(Weight("embeddings.token_type_embeddings.weight", 1, 8));
        var model = Inspect(config, tensors);
        Assert.Equal(PipelineBundle.ComponentRuntime, model.ForOperation("sentence-similarity").RequiredRuntime);
        config["pair_score"] = 1;
        Assert.Throws<NotSupportedException>(() => Inspect(config, tensors));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PairedProjectionUsesTheBoundHiddenWidth(bool projected)
    {
        var config = Description();
        config["pair_score"] = true;
        var tensors = Weights();
        tensors.RemoveAll(t => t.Name == "classifier.weight");
        string output = projected ? "classifier.out_proj.weight" : "classifier.weight";
        tensors.Add(Weight(projected ? "classifier.dense.weight" : "pre_classifier.weight", 5, 8));
        tensors.Add(Weight(output, 1, 5));
        var model = Inspect(config, tensors);
        Assert.Equal(PipelineBundle.ComponentRuntime, model.ForOperation("sentence-similarity").RequiredRuntime);
        Assert.False(model.ForAssignment("sentence-similarity", 1, null, PipelineBundle.Runtime)
            .SupportsAssignment("sentence-similarity", PipelineBundle.Runtime));
        Assert.False(model.Supports(Text));
        Assert.False(model.Supports(Token));
        tensors[^1] = Weight(output, 2, 5);
        Assert.Throws<NotSupportedException>(() => Inspect(config, tensors));
        tensors[^1] = Weight(output, 1, 8);
        Assert.Throws<NotSupportedException>(() => Inspect(config, tensors));
    }

    [Fact]
    public void PairedProjectionCannotHideAnIncompleteSecondHead()
    {
        var config = Description();
        config["pair_score"] = true;
        var tensors = Weights();
        tensors.RemoveAll(t => t.Name == "classifier.weight");
        tensors.Add(Weight("classifier.weight", 1, 8));
        Assert.Equal(PipelineBundle.Runtime, Inspect(config, tensors).ForOperation("sentence-similarity").RequiredRuntime);
        tensors.Add(Weight("classifier.dense.weight", 5, 8));
        Assert.Throws<NotSupportedException>(() => Inspect(config, tensors));
        tensors.Add(Weight("classifier.out_proj.weight", 2, 5));
        Assert.Throws<NotSupportedException>(() => Inspect(config, tensors));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MaskedTokenBiasCanBeStoredOnTheDecoderWhetherOrNotTheOutputIsTied(bool tied)
    {
        var config = Description("AcmeForMaskedLM");
        var tensors = Weights();
        tensors.RemoveAll(t => t.Name == "classifier.weight");
        tensors.Add(Weight("cls.predictions.transform.dense.weight", 8, 8));
        tensors.Add(Weight("cls.predictions.transform.LayerNorm.weight", 8));
        if (!tied) tensors.Add(Weight("cls.predictions.decoder.weight", 32, 8));
        tensors.Add(Weight("cls.predictions.decoder.bias", 32));
        var model = Inspect(config, tensors);
        Assert.True(model.Supports("fill-mask"));
        var network = model.Network!;
        Assert.Equal(tied, network.Includes("embeddings.word_embeddings.weight", new(network.Blocks - 1, 1)));
        Assert.Equal(PipelineBundle.ComponentRuntime, model.ForOperation("fill-mask").RequiredRuntime);
        Assert.Equal(PipelineBundle.Runtime, model.ForOperation(Features).RequiredRuntime);
        Assert.True(model.ForAssignment("fill-mask", 1, null, PipelineBundle.Runtime)
            .SupportsAssignment("fill-mask", PipelineBundle.Runtime));
        tensors[^1] = Weight("cls.predictions.decoder.bias", 8);
        Assert.Throws<NotSupportedException>(() => Inspect(config, tensors));
        tensors[^1] = Weight("cls.predictions.bias", 32);
        Assert.Equal(PipelineBundle.Runtime, Inspect(config, tensors).ForOperation("fill-mask").RequiredRuntime);
        tensors.Add(Weight("lm_head.dense.weight", 8, 8));
        tensors.Add(Weight("lm_head.layer_norm.weight", 8));
        Assert.Throws<NotSupportedException>(() => Inspect(config, tensors));
    }

    private static List<WeightSlice> Weights() =>
    [
        Weight("embeddings.word_embeddings.weight", 32, 8),
        Weight("embeddings.position_embeddings.weight", 64, 8),
        Weight("embeddings.LayerNorm.weight", 8),
        Weight("encoder.layer.0.attention.self.query.weight", 8, 8),
        Weight("encoder.layer.0.attention.self.key.weight", 8, 8),
        Weight("encoder.layer.0.attention.self.value.weight", 8, 8),
        Weight("encoder.layer.0.attention.output.dense.weight", 8, 8),
        Weight("encoder.layer.0.attention.output.LayerNorm.weight", 8),
        Weight("encoder.layer.0.intermediate.dense.weight", 16, 8),
        Weight("encoder.layer.0.output.dense.weight", 8, 16),
        Weight("encoder.layer.0.output.LayerNorm.weight", 8),
        Weight("classifier.weight", 3, 8)
    ];

    private static WeightSlice Weight(string name, params long[] dimensions) =>
        new(name, "model", 0, dimensions.Aggregate(4L, (n, v) => n * v), "F32", dimensions);
}
