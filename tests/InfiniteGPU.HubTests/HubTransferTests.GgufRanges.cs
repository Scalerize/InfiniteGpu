using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed partial class HubTransferTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GgufRedirectIsLocalToInspectionAndNeverReplacesThePinnedPath(bool expire)
    {
        byte[] file = GgufFile(gap: 32);
        string revision = new('e', 40);
        int redirects = 0, rejected = 0;
        var completed = new ConcurrentQueue<(long Start, long End)>();
        var handler = new Handler((req, _, _) =>
        {
            var uri = req.RequestUri!;
            if (uri.AbsolutePath.StartsWith("/api/", StringComparison.Ordinal))
                return Task.FromResult(ManifestReply(revision, file.Length));
            Assert.NotNull(req.Headers.Range);
            if (uri.IdnHost == "huggingface.co")
            {
                Assert.Equal($"/local/demo/resolve/{revision}/fixture.gguf", uri.AbsolutePath);
                int number = Interlocked.Increment(ref redirects);
                var response = new HttpResponseMessage(HttpStatusCode.Found);
                response.Headers.Location = new Uri($"https://cdn.hf.co/temporary?fixture={number}");
                return Task.FromResult(response);
            }
            Assert.Equal("cdn.hf.co", uri.IdnHost);
            var range = req.Headers.Range!.Ranges.Single();
            if (expire && uri.Query == "?fixture=1" && range.From > 0)
            {
                Interlocked.Increment(ref rejected);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            }
            completed.Enqueue((range.From!.Value, range.To!.Value));
            var body = Slice(req, file);
            body.RequestMessage = req;
            return Task.FromResult(body);
        });

        using var hub = new HubClient(handler);
        var bundle = await hub.InspectAsync("local/demo", revision, default);
        var model = Assert.IsType<HubRevision>(bundle.Decoder);
        var source = Assert.IsType<GgufSource>(model.Gguf);
        Assert.True(completed.Count > 1);
        Assert.Equal(expire ? completed.Count : 1, redirects);
        Assert.Equal(expire ? 1 : 0, rejected);
        Assert.All(completed, r => Assert.True(r.End < source.DataOffset));
        string cached = JsonSerializer.Serialize(bundle.ForCatalog());
        Assert.DoesNotContain("cdn.hf.co", cached);
        Assert.DoesNotContain("fixture=", cached);

        completed.Clear();
        int inspected = redirects;
        var work = new Workload(16, 8, ReturnToEmbedding: true) { StreamWeights = true };
        var manifest = await hub.ReadManifestAsync(model, new StageDefinition(model.Config, work, new(1, 2)), default);
        Assert.Equal(inspected + 1, redirects);
        Assert.Equal((source.TableOffset, source.DataOffset - 1), Assert.Single(completed));
        completed.Clear();
        using var cache = new TensorCache(_directory, Memory);
        var transfer = await cache.FetchAsync(hub, manifest, Memory, default);
        Assert.Equal(completed.Count, transfer.Requests);
        Assert.Equal(completed.Sum(r => r.End - r.Start + 1), transfer.DownloadedBytes);
        Assert.Equal(transfer.AssignedBytes, transfer.DownloadedBytes);
        Assert.Equal(0, transfer.ReusedBytes);
        Assert.All(completed, r => Assert.True(r.Start >= source.DataOffset));
        AssertContents(cache, manifest, file);
        completed.Clear();
        var warm = await cache.FetchAsync(hub, manifest, Memory, default);
        Assert.Empty(completed);
        Assert.Equal(0, warm.Requests);
        Assert.Equal(0, warm.DownloadedBytes);
        Assert.Equal(transfer.AssignedBytes, warm.ReusedBytes);
    }

    [Fact]
    public async Task GgufRedirectWithDifferentTotalSizeIsRejectedWithoutRereadingTheOrigin()
    {
        byte[] data = GgufFile();
        string revision = new('a', 40);
        int redirects = 0;
        var handler = new Handler((req, _, _) =>
        {
            var uri = req.RequestUri!;
            if (uri.AbsolutePath.StartsWith("/api/", StringComparison.Ordinal))
                return Task.FromResult(ManifestReply(revision, data.Length));
            if (uri.IdnHost == "huggingface.co")
            {
                redirects++;
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://cdn.hf.co/resolved?fixture=secret");
                return Task.FromResult(redirect);
            }
            var part = Slice(req, data);
            part.RequestMessage = req;
            var range = part.Content.Headers.ContentRange!;
            if (range.From > 0)
                part.Content.Headers.ContentRange = new ContentRangeHeaderValue(range.From.Value, range.To!.Value, data.Length + 1L);
            return Task.FromResult(part);
        });
        using var hub = new HubClient(handler);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => hub.InspectAsync("local/demo", revision, default));
        Assert.Equal(1, redirects);
        Assert.DoesNotContain("fixture=secret", error.ToString());
    }

    private static HttpResponseMessage ManifestReply(string revision, int size) =>
        new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new { sha = revision, siblings = new[] { new { rfilename = "fixture.gguf", size } } })
        };
}
