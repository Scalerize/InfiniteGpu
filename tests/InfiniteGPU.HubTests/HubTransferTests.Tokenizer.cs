using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Storage;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed partial class HubTransferTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TokenizersFromOneRevisionAreCachedPerSourceEvenWhenSizesMatch(bool digest)
    {
        byte[] first = """{"vocab":"root"}"""u8.ToArray();
        byte[] second = """{"vocab":"side"}"""u8.ToArray();
        Assert.Equal(first.Length, second.Length);
        var root = Fixture().Manifest.Revision with { VocabularyBytes = first.Length,
            VocabularyDigest = digest ? Convert.ToHexStringLower(SHA256.HashData(first)) : null };
        var compatibility = root with { CompatibleTokenizer = true,
            VocabularyDigest = digest ? Convert.ToHexStringLower(SHA256.HashData(second)) : null };
        int reads = 0;
        using var hub = new HubClient(new Handler((request, _, _) =>
        {
            string file = request.RequestUri!.AbsolutePath;
            bool compatible = file.EndsWith("/tokenizer-compat/tokenizer.json", StringComparison.Ordinal);
            Assert.Equal($"/{root.Repository}/resolve/{root.Commit}/" +
                (compatible ? "tokenizer-compat/" : "") + "tokenizer.json", file);
            reads++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new ByteArrayContent(compatible ? second : first) });
        }));
        using var cache = new TensorCache(_directory, Memory);
        string regular = await Read(root, first);
        string fallback = await Read(compatibility, second);
        Assert.NotEqual(regular, fallback);
        Assert.Equal(fallback, await Read(compatibility, second));
        Assert.Equal(regular, await Read(root, first));
        Assert.Equal(2, reads);

        // A shortened cached file is stale even when a local checksum matches it.
        await ReplaceAsync(regular, first[..^1]);
        Assert.Equal(regular, await Read(root, first));
        Assert.Equal(3, reads);
        if (digest)
        {
            await ReplaceAsync(fallback, first);
            Assert.Equal(fallback, await Read(compatibility, second));
            Assert.Equal(4, reads);
        }

        async Task<string> Read(HubRevision revision, byte[] expected)
        {
            var lease = JsonSerializer.Deserialize<HubRevision>(JsonSerializer.Serialize(revision))!;
            string path = await cache.FetchTokenizerAsync(hub, lease, default);
            Assert.Equal(expected, await File.ReadAllBytesAsync(Path.Combine(path, "tokenizer.json")));
            return path;
        }

        static async Task ReplaceAsync(string directory, byte[] content)
        {
            string path = Path.Combine(directory, "tokenizer.json");
            await File.WriteAllBytesAsync(path, content);
            await File.WriteAllTextAsync(path + ".sha256", Convert.ToHexString(SHA256.HashData(content)));
        }
    }

    [Fact]
    public async Task SelectionBoundsTheDeclaredTokenizerBeforeFetchingOrPublishingIt()
    {
        var revision = Fixture().Manifest.Revision with { VocabularyBytes = 2, CompatibleTokenizer = true,
            VocabularyDigest = Convert.ToHexString(SHA256.HashData("{}"u8)) };
        byte[] response = "[]"u8.ToArray();
        int reads = 0;
        using var hub = new HubClient(new Handler((_, _, _) =>
        {
            reads++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(response) });
        }));
        using var cache = new TensorCache(_directory, Memory);
        await Reject(revision with { ReadPolicy = new(MaxMetadataBytes: 1) });
        await Reject(revision with { VocabularyDigest = new string('z', 64) });
        Assert.Equal(0, reads);
        await Reject(revision);
        response = [1];
        await Reject(revision with { VocabularyDigest = null });
        response = [1, 2, 3];
        await Reject(revision with { VocabularyDigest = null });
        Assert.Equal(3, reads);
        Assert.Empty(Directory.GetFiles(_directory, "tokenizer*", SearchOption.AllDirectories));

        Task Reject(HubRevision model) => Assert.ThrowsAsync<InvalidDataException>(
            () => cache.FetchTokenizerAsync(hub, model, default));
    }

    [Fact]
    public void LocalAndHubVocabularyPrecedenceAgreeAndRespectTheMetadataBudget()
    {
        string compatibility = Directory.CreateDirectory(Path.Combine(_directory, "tokenizer-compat")).FullName;
        File.WriteAllText(Path.Combine(compatibility, "tokenizer.json"), "[]");
        Assert.Equal("[]"u8.ToArray(), LocalVocabulary.Build(_directory));
        Assert.Throws<InvalidDataException>(() => LocalVocabulary.Build(_directory, new(MaxMetadataBytes: 1)));
        File.WriteAllText(Path.Combine(_directory, "tokenizer.json"), "{}");
        Assert.Equal("{}"u8.ToArray(), LocalVocabulary.Build(_directory));
        File.WriteAllText(Path.Combine(_directory, "tokenizer.json"), "");
        Assert.Throws<InvalidDataException>(() => LocalVocabulary.Build(_directory));
    }
}
