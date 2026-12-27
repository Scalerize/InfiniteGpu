using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using InfiniteGPU.Desktop.Services.Inference;
using Xunit;

namespace InfiniteGPU.PartitionTests;

public sealed partial class NumpyInputWindowTests
{
    [Fact]
    public async Task OriginalAccessGrantIsRequiredAndRedirectMustBeTrusted()
    {
        using var remote = new Storage(Feed()) { Host = "untrusted.example" };
        using var client = remote.Client();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => remote.ReadAsync(client, 0, 3, auth: null));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            remote.ReadAsync(client, 0, 3, token: new CancellationToken(true)));
        Assert.Equal(0, remote.Grants);
        await Assert.ThrowsAsync<InvalidDataException>(() => remote.ReadAsync(client, 0, 3));
        Assert.Equal(1, remote.Grants);
        Assert.Empty(remote.Reads);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WholeResponseOrDigestStillSlicesTheOriginalRows(bool digest)
    {
        var file = Feed();
        if (digest) file = file with { Digest = Convert.ToHexString(SHA256.HashData(file.Bytes)) };
        using var remote = new Storage(file) { IgnoreRanges = !digest };
        using var client = remote.Client();
        var values = await remote.ReadAsync(client, 1, 3);
        Assert.Equal(Enumerable.Range(2 * 512, 2 * 512).Select(i => (float)i).ToArray(),
            Assert.Single(values).AsTensor<float>().ToArray());
        var read = Assert.Single(remote.Reads);
        Assert.False(read.Partial);
        Assert.Equal(file.Bytes.Length, read.Size);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CorruptionOutsideSelectedRowsStillFailsWholeFileValidation(bool digest)
    {
        var file = Feed();
        file = digest ? file with { Digest = Convert.ToHexString(SHA256.HashData(file.Bytes)) }
            : new File("mask", NumpyTensor.Encode(new bool[7 * 512], [7, 512], 1 << 20), 9);
        file.Bytes[^1] = 2;
        using var remote = new Storage(file);
        using var client = remote.Client();
        await Assert.ThrowsAsync<InvalidDataException>(() => remote.ReadAsync(client, 0, 3));
        Assert.False(Assert.Single(remote.Reads).Partial);
    }

    [Theory]
    [InlineData("weak", 1)]
    [InlineData("absent", 1)]
    [InlineData("incomplete", 1)]
    [InlineData("shifted", 1)]
    [InlineData("changed", 2)]
    [InlineData("absent", 2)]
    [InlineData("shifted", 2)]
    [InlineData("resized", 2)]
    [InlineData("length", 2)]
    [InlineData("compressed", 2)]
    [InlineData("full", 2)]
    [InlineData("precondition", 2)]
    [InlineData("redirect", 2)]
    [InlineData("unit", 2)]
    [InlineData("extra", 2)]
    public async Task APartialResponseMustRemainConsistentWithoutRetry(string error, int at)
    {
        using var remote = new Storage(Feed())
        {
            Transform = (attempt, response) =>
            {
                if (attempt != at) return;
                var headers = response.Content.Headers;
                var range = headers.ContentRange!;
                long first = range.From!.Value, last = range.To!.Value, total = range.Length!.Value;
                switch (error)
                {
                    case "weak": response.Headers.ETag = new("\"immutable-data\"", true); break;
                    case "absent": response.Headers.ETag = null; break;
                    case "incomplete": headers.ContentRange = new(first, last); break;
                    case "shifted": headers.ContentRange = new(first + 1, last + 1, total); break;
                    case "changed": response.Headers.ETag = new("\"updated\""); break;
                    case "resized": headers.ContentRange = new(first, last, total + 1); break;
                    case "length": headers.ContentLength = last - first; break;
                    case "compressed": headers.ContentEncoding.Add("gzip"); break;
                    case "full": response.StatusCode = HttpStatusCode.OK; break;
                    case "precondition": response.StatusCode = HttpStatusCode.PreconditionFailed; break;
                    case "redirect": response.StatusCode = HttpStatusCode.TemporaryRedirect; break;
                    case "unit": range.Unit = "items"; break;
                    case "extra":
                        response.Content.Dispose();
                        response.Content = new ByteArrayContent(new byte[last - first + 2]);
                        response.Content.Headers.ContentLength = last - first + 1;
                        response.Content.Headers.ContentRange = range;
                        break;
                }
            }
        };
        using var client = remote.Client();
        await Assert.ThrowsAsync<InvalidDataException>(() => remote.ReadAsync(client, 1, 3));
        Assert.Equal(at, remote.Reads.Count);
        Assert.Equal(1, remote.Grants);
    }

    [Theory]
    [InlineData("total")]
    [InlineData("cumulative")]
    [InlineData("unequal")]
    [InlineData("empty")]
    [InlineData("type")]
    [InlineData("truncated")]
    [InlineData("magic")]
    public async Task OriginalSizeTypeAndBatchAreCheckedBeforePayloadRead(string error)
    {
        var file = Feed();
        File[] files = error switch
        {
            "total" => [Feed(width: 40_000)],
            "cumulative" => [Feed("a", width: 23_000), Feed("b", width: 23_000)],
            "unequal" => [Feed("a", 7), Feed("b", 8)],
            "empty" => [Feed(rows: 2)],
            "type" => [file with { Type = 7 }],
            "truncated" => [file with { Bytes = file.Bytes[..^4] }],
            _ => [file]
        };
        if (error == "magic") file.Bytes[0] = 0;
        using var remote = new Storage(files);
        using var client = remote.Client();
        await Assert.ThrowsAsync<InvalidDataException>(() => remote.ReadAsync(client, 0, 3));
        var probe = Assert.Single(remote.Reads, r => r.Name == files[^1].Name);
        Assert.True(probe.Partial);
        Assert.Equal(0, probe.Start);
        Assert.InRange(probe.Size, 1, 256);
    }

    [Fact]
    public async Task SelectorMustMatchExistingUniqueNames()
    {
        using var remote = new Storage(Feed());
        using var client = remote.Client();
        await Assert.ThrowsAsync<InvalidDataException>(() => remote.ReadAsync(client, 0, 3, ["data", "data"]));
        Assert.Empty(remote.Reads);
        await Assert.ThrowsAsync<InvalidDataException>(() => remote.ReadAsync(client, 0, 3, ["data", "missing"]));
        await Assert.ThrowsAsync<InvalidDataException>(() => remote.ReadAsync(client, 0, 3, ["missing"]));
    }
}
