using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Azure.Storage.Blobs;
using InfiniteGPU.Backend.Features.Artifacts.Infrastructure;
using InfiniteGPU.Backend.Features.Auth.Infrastructure;
using InfiniteGPU.Backend.Features.Inference.Endpoints;
using InfiniteGPU.Backend.Features.Language.Application;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Backend.Features.Language.Infrastructure;
using InfiniteGPU.Backend.Features.OpenAI.Application;
using InfiniteGPU.Backend.Features.OpenAI.Domain;
using InfiniteGPU.Backend.Features.OpenAI.Endpoints;
using InfiniteGPU.Backend.Shared.Options;
using InfiniteGPU.Compute.Hub;
using Microsoft.AspNetCore.Builder;

namespace InfiniteGPU.ExecutionTests;

internal sealed partial class BrokerScenarios
{
    private const string ApiOwner = "completion-owner";
    private const string Model = "HuggingFaceTB/SmolLM2-135M";
    private const string ChatModel = "Qwen/Qwen2.5-0.5B-Instruct";
    private const string TextRoute = "/v1/completions";
    private const string ChatRoute = "/v1/chat/completions";
    private readonly string _key = "synthetic-" + Guid.NewGuid().ToString("N");
    private readonly string _empty = "empty-" + Guid.NewGuid().ToString("N");
    private readonly string _other = "other-" + Guid.NewGuid().ToString("N");
    private readonly string _streamKey = "stream-" + Guid.NewGuid().ToString("N");
    private readonly CompletionAccess _primary = new(ApiOwner, Guid.NewGuid());
    private Guid[] _devices = [Guid.NewGuid(), Guid.NewGuid()];

    // Pinned metadata exercises the real model parser and planner. Never issue an external request.
    private sealed class SyntheticHub : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = Present(request.RequestUri);
            Require(uri is { Scheme: "https", Host: "huggingface.co" } && request.Method == HttpMethod.Get);
            foreach (var model in CompletionModel.All)
            {
                if (uri.AbsolutePath == $"/api/models/{model.Id}/revision/{model.Revision}")
                    return Reply(new { sha = model.Revision, siblings = new[]
                    {
                        new { rfilename = "model.safetensors" }, new { rfilename = "tokenizer.json" },
                        new { rfilename = "config.json" }, new { rfilename = "generation_config.json" }
                    } });
                if (uri.AbsolutePath == $"/{model.Id}/resolve/{model.Revision}/generation_config.json")
                    return Reply(new { eos_token_id = new[] { 44, 43 }, max_length = 1, do_sample = true });
                if (uri.AbsolutePath == $"/{model.Id}/resolve/{model.Revision}/config.json")
                    return Reply(new
                    {
                        model_type = "llama", num_hidden_layers = 2, hidden_size = 64, intermediate_size = 96,
                        num_attention_heads = 4, num_key_value_heads = 2, max_position_embeddings = 512,
                        vocab_size = 1024, tie_word_embeddings = false, eos_token_id = 44
                    });
            }
            throw new InvalidOperationException("The completion test requested unexpected metadata.");
        }

        private static Task<HttpResponseMessage> Reply(object data) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(data) });
    }

    private void ConfigureCompletions(WebApplicationBuilder builder)
    {
        builder.Configuration.AddConfiguration(database.Settings);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:Key"] = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
            ["Inference:MaxBodyMiB"] = "1", ["Inference:MaxWaiters"] = "8", ["Inference:MaxWaitSeconds"] = "30",
            ["Inference:MaxBinaryFiles"] = "8", ["Inference:MaxQueuedPerTask"] = "1024", ["Inference:MaxConcurrentRequests"] = "16"
        });
        var services = builder.Services;
        services.AddSessionAuthentication();
        services.AddSingleton<TimeProvider>(database.Clock);
        services.AddSingleton<DispatchWakeup>();
        services.AddSingleton(_ => new HubClient(new SyntheticHub()));
        services.AddSingleton<ModelCatalog>();
        services.AddSingleton(new BlobServiceClient("UseDevelopmentStorage=true"));
        services.AddSingleton(Options.Create(new AzureStorageOptions()));
        services.AddSingleton<TaskArtifactStorage>();
        services.AddScoped<LanguageTaskHandler>();
        services.AddScoped(sp =>
        {
            var db = sp.GetRequiredService<AppDbContext>();
            return new TaskAssignmentService(new DispatchStore(db, database.Clock, database.Options,
                    sp.GetRequiredService<IOptions<LanguageOptions>>()),
                sp.GetRequiredService<DispatchWakeup>(), new ExecutionPlanService(db, database.Clock),
                new DistributedTrainingService(db), database.Options,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<TaskAssignmentService>.Instance,
                new ProviderArtifactVerifier(sp.GetRequiredService<TaskArtifactStorage>(), sp.GetRequiredService<IOptions<AzureStorageOptions>>()),
                completions: sp.GetRequiredService<CompletionFeed>(), broker: sp.GetRequiredService<ExecutionBroker>());
        });
        services.AddInference(builder.Configuration);
        services.AddOpenAiCompatibility(builder.Configuration);
        services.AddAuthorization();
    }

    private static LanguageOptions CompletionLimits(int sessions = 8)
    {
        var limits = Limits(maxSessions: sessions);
        limits.MaxNewTokens = 64;
        limits.FallbackWorkerMiB = 2048;
        limits.ChunkTokens = 128;
        limits.MaxPromptBytes = 131072;
        limits.MaxContext = 512;
        limits.MaxSequencesPerStep = 4;
        limits.MetadataCacheEntries = 32;
        limits.OfferLimit = 64;
        limits.MaxProfileAgeMinutes = 60;
        limits.ModelLookupSeconds = 10;
        return limits;
    }

    internal async Task RunCompletionsAsync()
    {
        await SeedApiAsync();
        var limits = CompletionLimits();
        await using var app = await HostAsync(limits, completions: true);
        using var http = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseProxy = false, MaxResponseDrainSize = 0
        }) { BaseAddress = new Uri(app.Urls.Single()), Timeout = TimeSpan.FromSeconds(45) };
        try
        {
            await GuardCasesAsync(app, http);
            await CompletionPricingAsync(app, http);
            await DetachedLimitAsync(app, http);
            await LiveTextAsync(app, http);
            await AdmissionRefusalsAsync(app, http);
            await TerminationAsync(app, http);
            await ChatAndBatchAsync(app, http);
            await InterruptionsAsync(app, http);
            await BeforeOutputAsync(app, http);
            await AfterOutputAsync(app, http);
            await FirstTextRevocationAsync(app, http);
            await DuringOutputRevocationAsync(app, http);
            await RevokedKeyAsync(app, http);
            await CheckPaymentsAsync();
        }
        finally { await app.StopAsync(CancellationToken.None); }
    }

    private async Task SeedApiAsync()
    {
        await using var db = database.Open();
        void AddUser(string name, string key, decimal balance)
        {
            db.Users.Add(new Entity.ApplicationUser { Id = name, UserName = name, Balance = balance });
            db.ApiKeys.Add(new Entity.ApiKey
            {
                Id = name == ApiOwner ? _primary.KeyId : Guid.NewGuid(), UserId = name, Key = key, Prefix = key[..16],
                CreatedAtUtc = database.Clock.GetUtcNow().UtcDateTime.AddMinutes(-1)
            });
        }
        AddUser(ApiOwner, _key, 10m);
        AddUser("other-owner", _other, 20m);
        AddUser("stream-owner", _streamKey, 10m);
        AddUser("empty-owner", _empty, 0m);
        for (int i = 0; i < _devices.Length; i++)
        {
            string worker = $"api-provider-{i}";
            db.Users.Add(new Entity.ApplicationUser { Id = worker, UserName = worker });
            db.Devices.Add(new Entity.Device
            {
                Id = _devices[i], ProviderUserId = worker, DeviceIdentifier = $"native-api-{i}", LastConnectionId = $"api-{i}",
                TotalRamBytes = 16L << 30, AvailableRamBytes = 12L << 30, AvailableDiskBytes = 16L << 30,
                LanguageMemoryBytes = 4L << 30, LanguageCacheBytes = 8L << 30, MaxConcurrentTasks = 1,
                SupportsLanguage = true, ProtocolVersion = 2, IsConnected = true,
                CapabilitiesMeasuredAtUtc = database.Clock.GetUtcNow().UtcDateTime
            });
        }
        await db.SaveChangesAsync(_ct);
    }

    private async Task<HttpResponseMessage> ApiAsync(HttpClient client, string path, object? body = null,
        string? key = null, string? replay = null, string? preference = null, bool headers = false,
        bool legacy = false, CancellationToken? token = null)
    {
        Require(client.BaseAddress!.IsLoopback);
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, path);
        if (key != "") request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key ?? _key);
        if (legacy) request.Headers.Add("X-Api-Key", _key);
        if (replay != null) request.Headers.Add("Idempotency-Key", replay);
        if (preference != null) request.Headers.Add("Prefer", preference);
        if (body != null) request.Content = body is string raw
            ? new StringContent(raw, Encoding.UTF8, "application/json") : JsonContent.Create(body);
        if (body is string { Length: > 1048576 }) request.Headers.ExpectContinue = true;
        return await client.SendAsync(request,
            headers ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead, token ?? _ct);
    }

    private async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode expected = HttpStatusCode.OK)
    {
        Require(response.Headers.CacheControl?.NoStore == true && response.StatusCode == expected,
            $"Expected {(int)expected}, received {(int)response.StatusCode}.");
        return await response.Content.ReadFromJsonAsync<JsonElement>(_ct);
    }

    private async Task ErrorAsync(HttpClient http, string path, HttpStatusCode status, object? body = null,
        string? key = null, string? replay = null, string? preference = null, bool legacy = false)
    {
        using var response = await ApiAsync(http, path, body, key, replay, preference, legacy: legacy);
        var error = (await JsonAsync(response, status)).GetProperty("error");
        CompletionFields(error, "message", "type", "param", "code");
        Require(error.GetProperty("code").ValueKind == JsonValueKind.String &&
            !error.GetRawText().Contains("private synthetic text") && !error.GetRawText().Contains(_key));
    }

    private async Task<Group> AssignAsync(WebApplication app, int seats)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var scheduler = scope.ServiceProvider.GetRequiredService<TaskAssignmentService>();
        var grants = (await scheduler.ReserveBatchAsync(_devices, _ct)).OrderBy(g => g.Subtask.ShardIndex).ToArray();
        Require(grants.Length == seats);
        var spec = Present(JsonSerializer.Deserialize<LanguageSpec>(grants[0].Subtask.ExecutionSpecJson, LanguageStore.Json));
        var leases = grants.Select(g => new WorkerLease(g.Subtask.Id, g.LeaseId,
            g.Subtask.DeviceId!.Value, g.Subtask.AssignedProviderId!, g.ConnectionId)).ToArray();
        database.Clock.Advance(1);
        return new Group(spec.Job, leases);
    }
}
