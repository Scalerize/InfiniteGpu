using System.Net;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class ModularDirectoryTests
{
    private const string Root = "fixture/relocated";
    private const string Original = "other/weights";
    private const string Library = "shared/helpers";
    private static readonly string Revision = new('a', 40);

    [Theory]
    [InlineData(Root, Library, "denoiser", false, true)]
    [InlineData(Original, Library, "denoiser", true, true)]
    [InlineData(Original, Root, "nested/model", true, false)]
    public async Task OnlyExternalRolesRequireIndependentPins(string weights, string helpers, string folder,
        bool separateWeights, bool separateHelpers)
    {
        using var fixture = new Listing(weights, helpers, folder);
        using var client = new HubClient(fixture);
        var failure = await Assert.ThrowsAsync<ModelLoadException>(() =>
            client.InspectAsync(Root, null, CancellationToken.None, new() { AutoResolveComponents = false }));
        Assert.Equal(ModelLoadFailure.NeedsBase, failure.Failure);
        var roles = Assert.IsType<ComponentRequirement[]>(failure.Alternatives?.Components);
        Assert.Equal((separateWeights ? 1 : 0) + (separateHelpers ? 4 : 0), roles.Length);
        if (separateWeights)
        {
            var transformer = Assert.Single(roles, role => role.Role == "transformer");
            Assert.Equal(Original + "/" + folder, Assert.Single(transformer.Candidates));
        }
        else Assert.DoesNotContain(roles, role => role.Role == "transformer");
        foreach (var role in roles.Where(role => role.Role != "transformer"))
            Assert.Equal(Library + "/" + role.Role, Assert.Single(role.Candidates));
        Assert.Equal(2, fixture.Reads);
    }

    [Fact]
    public async Task ALocalReferenceCannotEscapeTheSelectedFolder()
    {
        using var fixture = new Listing(Root, Library, "outside", "selected/");
        using var client = new HubClient(fixture);
        var error = await Assert.ThrowsAsync<NotSupportedException>(() =>
            client.InspectAsync(Root + "/selected", null, CancellationToken.None));
        Assert.Contains("outside the selected folder", error.Message);
        Assert.Equal(2, fixture.Reads);
    }

    private sealed class Listing(string weights, string helpers, string folder, string prefix = "") : HttpMessageHandler
    {
        public int Reads { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            static object?[] Role(string repo, string subfolder, string library, string type) =>
                [null, null, new { repo, subfolder, type_hint = new[] { library, type } }];
            var index = JsonSerializer.SerializeToUtf8Bytes(new
            {
                _class_name = "WanModularPipeline", _blocks_class_name = "WanRTBlocks",
                num_frames_per_block = 3, kv_cache_num_frames = 3,
                transformer = Role(weights, folder, "diffusers", "AutoModel"),
                text_encoder = Role(helpers, "text_encoder", "transformers", "UMT5EncoderModel"),
                tokenizer = Role(helpers, "tokenizer", "transformers", "T5TokenizerFast"),
                vae = Role(helpers, "vae", "diffusers", "AutoencoderKLWan"),
                scheduler = Role(helpers, "scheduler", "diffusers", "UniPCMultistepScheduler")
            });
            string name = prefix + "modular_model_index.json";
            string path = request.RequestUri!.AbsolutePath;
            Reads++;
            if (path == $"/api/models/{Root}/revision/main")
                return Bytes(JsonSerializer.SerializeToUtf8Bytes(new
                    { sha = Revision, siblings = new[] { new { rfilename = name, size = index.Length } } }));
            Assert.Equal($"/{Root}/resolve/{Revision}/{name}", path);
            return Bytes(index);

            static Task<HttpResponseMessage> Bytes(byte[] data) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) });
        }
    }
}
