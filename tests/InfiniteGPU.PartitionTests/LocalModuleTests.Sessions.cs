using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Delegation;
using InfiniteGPU.Desktop.Services.Partitioning;
using InfiniteGPU.Runtime.Delegation;
using Xunit;

namespace InfiniteGPU.PartitionTests;

public sealed partial class LocalModuleTests
{
    [Theory]
    [InlineData("network", RunTarget.Network, "/api/tasks/region-quote")]
    [InlineData("mixed", RunTarget.Mixed, "/api/mixed/tasks/region-quote")]
    [InlineData("personal", RunTarget.Personal, "/api/personal/tasks/region-quote")]
    public async Task DynamicReviewBindsInputsOnlyOncePerQuoteAndNeverLeaksTheServerOffer(
        string target, RunTarget destination, string endpoint)
    {
        using var host = new ReviewHost(destination, endpoint);
        var sessions = new PythonSessions(host);
        var taskId = Guid.NewGuid();
        var request = Command(new { version = 1, taskId, target, mode = "inference", name = "Test" });
        Assert.Equal("denied", State(await sessions.PrepareAsync(request)));
        await sessions.UpdateAccountAsync("account-a");
        var selected = await sessions.PrepareAsync(request);
        Assert.Equal("ready", State(selected));
        Assert.Empty(host.Requests);
        var id = selected!["model"]!["modelId"]!.GetValue<Guid>();
        var input = Command(new { version = 1, taskId, modelId = id, inputs = new[] { new { name = "x", json = "[[3.25],[0]]" } } });
        var forged = (JsonObject)input.DeepClone();
        forged["inputs"]![0]!["path"] = "untrusted.npy";
        Assert.Equal("invalid", State(await sessions.QuoteAsync(forged, [])));
        Assert.Empty(host.Requests);

        var initial = await sessions.QuoteAsync(input, []);
        Assert.Equal("ready", State(initial));
        Assert.NotNull(initial!["quote"]);
        Assert.Equal(8192, initial["quote"]!["maxCalls"]!.GetValue<int>());
        Assert.Equal(2097152, initial["quote"]!["maxOperations"]!.GetValue<int>());
        Assert.Equal(target, initial["quote"]!["target"]!.GetValue<string>());
        var first = initial["quote"]!["quoteId"]!.GetValue<Guid>();
        var submitted = Assert.Single(host.Requests);
        Assert.Null(submitted.MaxCalls);
        Assert.Null(submitted.MaxOperations);
        Assert.Equal(2L << 30, submitted.MaxTransferBytes);
        Assert.DoesNotContain(submitted.ScopeSha256, initial.ToJsonString());
        Assert.DoesNotContain(host.ServerId.ToString("N"), initial.ToJsonString());
        Assert.NotEqual(host.ServerId, first);

        var fileInput = Command(new { version = 1, taskId, modelId = id, inputs = new[] { new { name = "x" } } });
        Assert.Equal("invalid", State(await sessions.QuoteAsync(fileInput, ["untrusted.npy"])));
        var fromFile = await sessions.QuoteAsync(fileInput, [host.FileHandle]);
        Assert.Equal("ready", State(fromFile));
        Assert.Equal(2, host.Requests.Count);
        Assert.NotEqual(submitted.ScopeSha256, host.Requests[1].ScopeSha256);
        var next = fromFile!["quote"]!["quoteId"]!.GetValue<Guid>();
        Assert.NotEqual(next, first);
        JsonNode Start(Guid quoteId) => Command(new { version = 1, taskId, quoteId, confirmed = true });
        Assert.Equal("expired", State(await sessions.StartAsync(Start(first))));
        Assert.Equal(0, host.Authorizations);
        Assert.Equal("canceled", State(await sessions.StartAsync(Start(next))));
        Assert.Equal("expired", State(await sessions.StartAsync(Start(next))));
        Assert.Equal(1, host.Authorizations);
        Assert.Equal(2, host.Requests.Count);
        Assert.False(host.Busy);
        Assert.Empty((await sessions.ListAsync(Command(new { version = 1 })))!["sessions"]!.AsArray());
        await sessions.ClearAsync();
    }

    [Fact]
    public async Task DynamicDraftLosesAccessOnNavigationAndAccountChange()
    {
        using var host = new ReviewHost(RunTarget.Network, "/api/tasks/region-quote");
        var sessions = new PythonSessions(host);
        await sessions.UpdateAccountAsync("account-a");
        long generation = sessions.AccountGeneration;
        var taskId = Guid.NewGuid();
        var prepare = Command(new { version = 1, taskId, target = "network", mode = "inference", name = "Draft" });
        var first = await sessions.PrepareAsync(prepare);
        JsonNode Bind(JsonNode draft) => Command(new
        {
            version = 1, taskId, modelId = draft["model"]!["modelId"]!.GetValue<Guid>(),
            inputs = new[] { new { name = "x", json = "[[1],[2]]" } }
        });
        sessions.DiscardReview();
        Assert.Equal("expired", State(await sessions.QuoteAsync(Bind(first!), [])));
        var second = await sessions.PrepareAsync(prepare);
        await sessions.UpdateAccountAsync("account-a");
        Assert.Equal(generation, sessions.AccountGeneration);
        var quote = await sessions.QuoteAsync(Bind(second!), []);
        Assert.Equal("ready", State(quote));
        await sessions.UpdateAccountAsync("account-b");
        Assert.NotEqual(generation, sessions.AccountGeneration);
        Assert.Equal("expired", State(await sessions.StartAsync(Command(new
        {
            version = 1, taskId, quoteId = quote!["quote"]!["quoteId"]!.GetValue<Guid>(), confirmed = true
        }))));
        Assert.Equal("expired", State(await sessions.QuoteAsync(Bind(second!), [])));
        Assert.Equal(0, host.Authorizations);
        await sessions.UpdateAccountAsync(null);
        Assert.Equal("denied", State(await sessions.PrepareAsync(prepare)));
        Assert.Single(host.Requests);
    }

    private static JsonNode Command(object body) => JsonSerializer.SerializeToNode(body, JsonSerializerOptions.Web)!;
    private static string State(JsonNode? response) => response!["status"]!.GetValue<string>();

    private sealed class ReviewHost(RunTarget destination, string endpoint) :
        HttpMessageHandler, IPythonSessionHost, IRegionArtifacts
    {
        private readonly CancellationTokenSource _stop = new();
        private HttpClient? _http;
        internal readonly List<RegionQuoteRequest> Requests = [];
        internal readonly Guid ServerId = Guid.NewGuid();
        internal object FileHandle { get; } = new();
        internal int Authorizations { get; private set; }
        internal bool Busy { get; private set; }
        public bool Available => true;
        public bool HasAccess => true;
        public bool Closing => false;
        public CancellationToken Lifetime => _stop.Token;
        public Task UpdateAccountAsync(string? token) => Task.CompletedTask;
        public bool TryOpenDialog()
        {
            if (Busy) return false;
            Busy = true;
            return true;
        }
        public void EndDialog() => Busy = false;
        public async Task<LocalModuleBundle?> PickAsync(CancellationToken ct)
        {
            var files = Files();
            files.Remove("x.npy");
            return await Wizard(files);
        }
        public string[] ResolveInputs(IReadOnlyList<object> files) => files.Select(item =>
            ReferenceEquals(item, FileHandle) ? "sample.npy" : throw new InvalidDataException()).ToArray();
        public Task<byte[]> ReadAsync(string path, int remaining, CancellationToken ct) =>
            path == "sample.npy" ? Task.FromResult(ArrayFile()) : throw new InvalidDataException();

        public RegionApi CreateApi() => new(_http ??= new HttpClient(this, false)
            { BaseAddress = new Uri("https://session.test") }, () => "synthetic", this);

        public Task<bool> ConfirmAsync(RegionQuoteDto quote, CancellationToken ct)
        {
            Assert.Equal(destination, quote.Target);
            Assert.Equal(ServerId.ToString("N"), quote.QuoteId);
            ++Authorizations;
            return Task.FromResult(false);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(endpoint, request.RequestUri!.AbsolutePath);
            Assert.Equal(HttpMethod.Post, request.Method);
            var limits = await request.Content!.ReadFromJsonAsync<RegionQuoteRequest>(ct);
            Assert.NotNull(limits);
            Requests.Add(limits);
            bool own = destination == RunTarget.Personal;
            var quote = new RegionQuoteDto(ServerId.ToString("N"), DateTimeOffset.UtcNow.AddMinutes(2),
                destination, own ? "0" : "0.00025", own ? "0" : "2.048", limits.ScopeSha256, 8192, 2097152)
                { RegionReuseVersion = RegionSourceDigests.Version, ReuseSources = true };
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(quote), RequestMessage = request };
        }

        public Task<string> SaveAsync(byte[] archive, CancellationToken ct) => throw new InvalidOperationException();
        public bool IsStorage(Uri address) => false;
        public Task<byte[]> DownloadAsync(string reference, int limit, CancellationToken ct) =>
            throw new InvalidOperationException();
        public void Enqueue(Action update) => update();
        public void NotifyProgress() { }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _stop.Cancel();
                _stop.Dispose();
                _http?.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
