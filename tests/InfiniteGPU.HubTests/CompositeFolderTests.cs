using System.Net;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class CompositeFolderTests
{
    private const string Root = "fixture/collection";
    private static readonly string Revision = new('a', 40);

    [Theory]
    [InlineData("model_index.json")]
    [InlineData("modular_model_index.json")]
    public async Task DiscoverPipelineAlongsideItsLocalComponentsAndExport(string index)
    {
        var choices = await DiscoverAsync(Root + "/versions",
        [
            "versions/current/" + index,
            "versions/current/text_encoder/config.json", "versions/current/text_encoder/model.safetensors",
            "versions/current/vae/config.json", "versions/current/vae/diffusion_pytorch_model.bin",
            "versions/current/encoder.onnx",
            "versions2/foreign/model_index.json", "versions2/foreign/net/config.json", "versions2/foreign/net/model.bin",
            "versions/../escape/model_index.json", "versions/../escape/net/config.json", "versions/../escape/net/model.bin"
        ], ModelLoadFailure.GraphAvailable);

        const string prefix = Root + "/versions/current";
        Assert.Equal([prefix, prefix + "/text_encoder", prefix + "/vae"], choices.Variants);
        Assert.Equal("versions/current/encoder.onnx", Assert.Single(choices.Graphs));
    }

    [Fact]
    public async Task ReserveRoomForParentsBeforeTruncatingIndividualCheckpoints()
    {
        string[] paths = [
            .. Enumerable.Range(0, 40).SelectMany(i => new[] { $"unit{i:D2}/config.json", $"unit{i:D2}/model.bin" }),
            "z/model_index.json", "z/modular_model_index.json", "z/encoder/config.json", "z/encoder/model.bin",
            "x/complete/modular_model_index.json", "x/complete/decoder/config.json", "x/complete/decoder/model.bin"
        ];
        foreach (var listing in new[] { paths, paths.Reverse().ToArray() })
        {
            var choices = await DiscoverAsync(Root, listing);
            Assert.Equal(32, choices.Variants.Length);
            Assert.Contains(Root + "/z", choices.Variants);
            Assert.Contains(Root + "/x/complete", choices.Variants);
            Assert.Equal(choices.Variants.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal), choices.Variants);
        }
    }

    [Fact]
    public async Task IgnoreUnpairedRolesOrIndexesAndPathsThatCannotSelectAFolder()
    {
        var choices = await DiscoverAsync(Root,
        [
            "single/config.json", "single/model.bin",
            "orphan/model_index.json", "orphan/encoder/config.json", "orphan/decoder/model.bin",
            "ancestor/modular_model_index.json", "ancestor/deeper/net/config.json", "ancestor/deeper/net/model.bin",
            "misleading.safetensors/model_index.json", "misleading.safetensors/text/config.json",
            "misleading.safetensors/text/model.bin",
            "../escape/model_index.json", "../escape/net/config.json", "../escape/net/model.bin",
            "invalid path/model_index.json", "invalid path/net/config.json", "invalid path/net/model.bin"
        ]);
        Assert.Equal([Root + "/ancestor/deeper/net", Root + "/misleading.safetensors/text", Root + "/single"],
            choices.Variants);
    }

    [Theory]
    [InlineData("HighNoise", "LowNoise")]
    [InlineData("LowNoise", "HighNoise")]
    public async Task AmbiguousPairedExpertsReturnOnlyPathsWithinSelectedFolder(string selected, string other)
    {
        var choices = await DiscoverAsync(Root + "/" + selected,
        [
            selected + "/first.gguf", selected + "/second.gguf", selected + "/export.onnx",
            other + "/foreign.gguf", other + "/unrelated.onnx", "elsewhere/model.onnx"
        ], ModelLoadFailure.GraphAvailable);
        Assert.Equal([Root + "/" + selected + "/first.gguf", Root + "/" + selected + "/second.gguf"], choices.Variants);
        Assert.Equal(selected + "/export.onnx", Assert.Single(choices.Graphs));
        Assert.Equal(["first.gguf", "second.gguf"], choices.ProgramFiles!);
    }

    private static async Task<ModelAlternatives> DiscoverAsync(string model, string[] paths,
        ModelLoadFailure expected = ModelLoadFailure.SelectVariant)
    {
        using var listing = new Listing(paths);
        using var client = new HubClient(listing);
        var failure = await Assert.ThrowsAsync<ModelLoadException>(() =>
            client.InspectAsync(model, Revision, default, new() { IncludeAlternatives = true }));
        Assert.Equal(expected, failure.Failure);
        var choices = Assert.IsType<ModelAlternatives>(failure.Alternatives);
        Assert.Equal(1, listing.Reads);
        Assert.Equal(Root, choices.Repository);
        Assert.Equal(Revision, choices.Revision);
        return choices;
    }

    private sealed class Listing(string[] paths) : HttpMessageHandler
    {
        public int Reads { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            // The picker must not fetch a candidate's index, configuration or weights.
            Assert.Equal($"/api/models/{Root}/revision/{Revision}", request.RequestUri!.AbsolutePath);
            ++Reads;
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new
            {
                sha = Revision, siblings = paths.Select(path => new { rfilename = path, size = 4096 })
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
        }
    }
}
