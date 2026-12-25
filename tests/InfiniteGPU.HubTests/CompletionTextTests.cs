using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class CompletionTextTests
{
    private static DecoderConfig Config() => DecoderConfig.Parse("""
        {"model_type":"qwen2","num_hidden_layers":1,"hidden_size":24,"intermediate_size":32,
        "num_attention_heads":3,"num_key_value_heads":1,"max_position_embeddings":128,
        "vocab_size":47,"eos_token_id":43}
        """u8);

    [Theory]
    [InlineData("-1")]
    [InlineData("47")]
    [InlineData("1.2")]
    [InlineData("[]")]
    [InlineData("true")]
    [InlineData("[2,null]")]
    [InlineData("[2,\"text\"]")]
    public void RejectsInvalidTerminators(string ids)
    {
        var metadata = Encoding.UTF8.GetBytes($"{{\"eos_token_id\":{ids}}}");
        Assert.Throws<InvalidDataException>(() => Config().WithGenerationSettings(metadata));
    }

    [Fact]
    public void CountsButNeverDecodesAnEndMarkerEvenWhenItIsTheFirstPrediction()
    {
        var output = new CompletionText(8, null, _ => throw new InvalidOperationException("EOS reached decoder."));
        Assert.True(output.Append(43, terminal: true));
        Assert.Equal(1, output.Count);
        Assert.Equal(43, output.EndTokenId);
        Assert.Equal("stop", output.FinishReason);
        Assert.Equal("", output.StreamingPrefix(true));
        Assert.Throws<InvalidOperationException>(() => output.Append(10));

        var second = new CompletionText(2, ["STOP"], ids => string.Concat(ids.Select(i => i == 5 ? "Yes" : "<eos>")));
        Assert.False(second.Append(5));
        Assert.True(second.Append(43, terminal: true));
        Assert.Equal("Yes", second.Text);
        Assert.Equal("stop", second.FinishReason);
        Assert.Equal(2, second.Count);
    }

    private sealed class ModelSettings(string? omit = null, string checkpoint = "model.safetensors") : HttpMessageHandler
    {
        internal const string Revision = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            const string model = "offline/fixture";
            var path = request.RequestUri!.AbsolutePath;
            var weights = WeightLayout.ForStage(Config().Shape, new(0, 1), false)
                .Where(s => s.Name != omit)
                .Select(s => new WeightSlice(s.Name, checkpoint, 0, 2 * s.Elements, "BF16", s.Dimensions)).ToArray();
            var header = HubClient.CompactHeader(weights);
            var length = header.Length + weights.Sum(t => t.Length);
            if (path == $"/{model}/resolve/{Revision}/{checkpoint}")
            {
                var range = request.Headers.Range!.Ranges.Single();
                int start = (int)range.From!.Value, end = (int)range.To!.Value;
                var file = new byte[length];
                header.CopyTo(file, 0);
                var content = new ByteArrayContent(file, start, end - start + 1);
                content.Headers.ContentRange = new(start, end, length);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content });
            }
            object body = path switch
            {
                "/api/models/" + model + "/revision/" + Revision => new
                {
                    sha = Revision, cardData = new { license = "apache-2.0" },
                    siblings = new[] { "config.json", "generation_config.json", "tokenizer.json", checkpoint }
                        .Where(name => name != omit).Select(name => new { rfilename = name, size = name == checkpoint ? length : 256 })
                },
                "/" + model + "/resolve/" + Revision + "/config.json" => new
                {
                    model_type = "custom_type", hidden_size = 24, torch_dtype = "float32",
                    num_attention_heads = 3, num_key_value_heads = 1, max_position_embeddings = 128,
                    vocab_size = 47, eos_token_id = 43
                },
                "/" + model + "/resolve/" + Revision + "/generation_config.json" =>
                    new { eos_token_id = new[] { 45, 45, 0 }, temperature = 0.7, max_length = 1 },
                _ => throw new InvalidOperationException("An unexpected model file was requested.")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(body) });
        }
    }

    [Fact]
    public async Task CombinesOnlyEndIdsFromTheSamePinnedModelAndGenerationSettings()
    {
        using var hub = new HubClient(new ModelSettings());
        var model = await hub.ResolveAsync("offline/fixture", ModelSettings.Revision, CancellationToken.None);
        Assert.True(model.Config.IsEnd(43));
        Assert.True(model.Config.IsEnd(45));
        Assert.True(model.Config.IsEnd(0));
        Assert.False(model.Config.IsEnd(1));
        Assert.Equal(3, model.Config.EosTokenId!.Value.GetArrayLength());
        Assert.Equal(128, model.Config.Shape.Context);
        Assert.True(Config().WithGenerationSettings("""{"eos_token_id":4}"""u8).IsEnd(4));
        Assert.True(Config().WithGenerationSettings("""{"max_length":5}"""u8).IsEnd(43));
    }

    [Theory]
    [InlineData("model.safetensors")]
    [InlineData("weights.safetensors")]
    public async Task SelectionAndDistributedManifestUseTheSameWeightGeometry(string file)
    {
        using var hub = new HubClient(new ModelSettings(checkpoint: file));
        var policy = new HubReadPolicy(10240, 32768, 8);
        var bundle = (await hub.InspectAsync("offline/fixture", ModelSettings.Revision, default, policy)).ForCatalog();
        var model = Assert.IsType<HubRevision>(bundle.Decoder);
        Assert.Equal("qwen2", model.Config.ModelType);
        Assert.Equal("bfloat16", model.Config.Dtype);
        Assert.Equal(1, model.Config.NumHiddenLayers);
        Assert.Equal(32, model.Config.IntermediateSize);
        Assert.Equal(policy, model.ReadPolicy);
        var manifest = await hub.ReadManifestAsync(model, new(model.Config, new(64, 32), new(0, 1)), default);
        Assert.Equal(WeightLayout.ForStage(model.Config.Shape, new(0, 1), false).Count(), manifest.Weights.Length);
        Assert.All(manifest.Weights, w => Assert.EndsWith(file, model.File(w.Slice.File).AbsolutePath));
    }

    [Theory]
    [InlineData("tokenizer.json")]
    [InlineData("model.layers.0.input_layernorm.weight")]
    [InlineData("model.layers.0.self_attn.k_proj.bias")]
    public async Task RejectsMissingDecoderInputsAtSelection(string omit)
    {
        using var hub = new HubClient(new ModelSettings(omit));
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            hub.InspectAsync("offline/fixture", ModelSettings.Revision, default));
    }

    [Fact]
    public void HidesTheLongestOverlappingStopAndCountsAllGeneratedTokens()
    {
        string[] chunks = [" before", " En", "d", "!", " never"];
        var output = new CompletionText(8, ["End!", "nd!"], ids => string.Concat(ids.Select(i => chunks[i])));
        Assert.False(output.Append(0));
        Assert.False(output.Append(1));
        Assert.Equal(" before ", output.StreamingPrefix(false));
        Assert.False(output.Append(2));
        Assert.Equal(" before ", output.StreamingPrefix(false));
        Assert.True(output.Append(3));
        Assert.Equal(" before ", output.StreamingPrefix(true));
        Assert.Equal(4, output.Count);
        Assert.Throws<InvalidOperationException>(() => output.Append(4));
    }

    [Fact]
    public void AnUnfinishedMarkerRemainsPresentAtTheLengthLimit()
    {
        var output = new CompletionText(1, ["STOP"], _ => "no ST");
        Assert.False(output.Append(32));
        Assert.Equal("no ", output.StreamingPrefix(false));
        Assert.Equal("no ST", output.StreamingPrefix(true));
    }

    [Fact]
    public void EarlyUnicodeFragmentsCannotLeakOrReplaceAStreamedPrefix()
    {
        var output = new CompletionText(4, ["🌍!"], ids => ids.Count() switch
        {
            1 => "a\uFFFD",
            2 => "a🌍",
            _ => "a🌍!tail"
        });
        Assert.False(output.Append(1));
        Assert.Equal("a", output.StreamingPrefix(false));
        Assert.False(output.Append(2));
        Assert.Equal("a", output.StreamingPrefix(false));
        Assert.True(output.Append(3));
        Assert.Equal("a", output.Text);
    }
}
