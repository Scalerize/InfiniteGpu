using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services;
using Xunit;

namespace InfiniteGPU.PartitionTests;

/// <summary>In-memory API and storage origins. No sockets, real bearer tokens or storage credentials.</summary>
internal sealed class ArtifactLoopback : HttpMessageHandler
{
    internal const string Token = "test-token";
    private const string Api = "https://api.example.test/";
    private const string Host = "artifacts.example.test";
    private readonly ConcurrentDictionary<string, string> _paths = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte[]> _files = new(StringComparer.Ordinal);
    private int _attempts;
    internal ExecutionSettings Settings { get; } = new()
    {
        MaxInputMiB = 8, MaxArtifactMiB = 64, MaxSessionModelMiB = 64, SessionIdleSeconds = 20,
        TransferSeconds = 30, StorageHost = Host
    };
    internal bool Corrupt { get; set; }
    internal bool InjectExternalUpload { get; set; }
    internal bool InjectExternalDownload { get; set; }
    internal bool WrongReference { get; set; }
    internal int UploadCount => _files.Count;
    internal int TicketCount => _paths.Count;
    internal int AttemptCount => Volatile.Read(ref _attempts);
    internal Func<byte[], CancellationToken, Task>? BeforePut { get; set; }
    internal InputParsingService Inputs { get; }
    internal OutputParsingService Outputs { get; }
    internal HttpClient Client { get; }

    internal ArtifactLoopback()
    {
        Client = new HttpClient(this, disposeHandler: false) { BaseAddress = new Uri(Api) };
        var artifacts = new ArtifactClient(Client, Settings);
        var tokenizer = new TokenizerService();
        Inputs = new InputParsingService(artifacts, tokenizer, Settings);
        Outputs = new OutputParsingService(Client, artifacts, tokenizer, Settings);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var address = request.RequestUri!;
        if (address.Host == "api.example.test")
        {
            Assert.Equal($"Bearer {Token}", request.Headers.Authorization?.ToString());
            if (request.Method == HttpMethod.Post)
            {
                Assert.Equal("/api/tasks/upload-url", address.AbsolutePath);
                using var doc = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(token));
                var json = doc.RootElement;
                Assert.Equal(2, json.GetProperty("fileType").GetInt32());
                var reference = ArtifactReference.Create(json.GetProperty("taskId").GetGuid(),
                    json.GetProperty("subtaskId").GetGuid(), TaskUploadFileType.Output,
                    json.GetProperty("inputName").GetString()!, json.GetProperty("fileExtension").GetString()!);
                var path = $"/binary/{Guid.NewGuid():N}";
                Assert.True(_paths.TryAdd(reference, path));
                var host = InjectExternalUpload ? "other.example.test" : Host;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new
                    {
                        blobUri = WrongReference ? reference + "mutated" : reference,
                        uploadUri = $"https://{host}{path}?sig=write-only"
                    })
                };
            }
            Assert.Equal(HttpMethod.Get, request.Method);
            string key = _paths[address.PathAndQuery];
            var destination = InjectExternalDownload ? "other.example.test" : Host;
            return new HttpResponseMessage(HttpStatusCode.TemporaryRedirect)
            {
                Headers = { Location = new Uri($"https://{destination}{key}?sig=read-only") }
            };
        }

        Assert.Equal(Host, address.Host);
        Assert.Null(request.Headers.Authorization);
        if (request.Method == HttpMethod.Put)
        {
            Assert.Equal("?sig=write-only", address.Query);
            Assert.Equal("BlockBlob", request.Headers.GetValues("x-ms-blob-type").Single());
            var bytes = await request.Content!.ReadAsByteArrayAsync(token);
            Assert.Equal(bytes.Length, request.Content.Headers.ContentLength);
            Interlocked.Increment(ref _attempts);
            if (BeforePut is { } intercept) await intercept(bytes, token);
            token.ThrowIfCancellationRequested();
            Assert.True(_files.TryAdd(address.AbsolutePath, bytes));
            return new HttpResponseMessage(HttpStatusCode.Created);
        }
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("?sig=read-only", address.Query);
        var payload = _files[address.AbsolutePath].ToArray();
        if (Corrupt) payload[^1] ^= 1;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) Client.Dispose();
        base.Dispose(disposing);
    }
}
