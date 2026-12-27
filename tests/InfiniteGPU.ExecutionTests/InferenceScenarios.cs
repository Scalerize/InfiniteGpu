using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Azure.Storage.Blobs;
using InfiniteGPU.Backend.Features.Artifacts.Infrastructure;
using InfiniteGPU.Backend.Features.Auth.Infrastructure;
using InfiniteGPU.Backend.Features.Inference.Endpoints;
using InfiniteGPU.Backend.Features.Language.Application;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Backend.Features.Language.Infrastructure;
using InfiniteGPU.Backend.Features.OpenAI.Endpoints;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Tasks.Application;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Backend.Features.Templates.Infrastructure;
using InfiniteGPU.Backend.Features.Templates.Web;
using InfiniteGPU.Backend.Shared.Options;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.DispatchTests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;

namespace InfiniteGPU.ExecutionTests;

internal static class InferenceScenarios
{
    private const string Owner = "api-local";
    private const string Provider = "api-worker";
    private const int MaxItems = 1024;
    private const long GiB = 1L << 30;
    private sealed record AcceptedRun(Guid TaskId, Guid TemplateId, int TemplateVersion, TaskState Status,
        bool Synthetic, string MaximumUsd, string Location, bool Replayed);
    private sealed record Tensor(string TensorName, string PayloadType, string Payload);
    private static readonly Func<AppDbContext, string, Guid, Guid, CancellationToken, Task<int>> RunCount =
        EF.CompileAsyncQuery((AppDbContext d, string user, Guid key, Guid id, CancellationToken ct) =>
            d.Tasks.Count(t => t.UserId == user && t.BillingKeyId == key && t.TemplateId == id && t.PricingJson != null));

    private static Entity.ApiKey NewKey()
    {
        var key = "test-" + Guid.NewGuid().ToString("N");
        return new Entity.ApiKey { UserId = Owner, Key = key, Prefix = key[..16], TemplatesOnly = true, Synthetic = true };
    }

    private static async Task<Guid> PublishAsync(AppDbContext data, Entity.ApiKey key, Entity.ApiKey other, CancellationToken ct)
    {
        data.Users.AddRange(new Entity.ApplicationUser { Id = Owner, UserName = Owner, Balance = 20 },
            new Entity.ApplicationUser { Id = Provider, UserName = Provider });
        data.ApiKeys.AddRange(key, other);
        var id = Guid.NewGuid();
        var legacy = new Entity.Task
        {
            Id = id, Type = TaskType.Inference, UserId = Owner, FillBindingsViaApi = true, Name = "ONNX template",
            RequiredRamBytes = GiB, RequiredDiskBytes = GiB,
            OnnxModelBlobUri = ArtifactReference.Create(id, Guid.NewGuid(), TaskUploadFileType.Model, "model", "onnx"),
            InferenceBindings = [new Entity.TaskInferenceBinding { TensorName = "x", PayloadType = InferencePayloadType.Json }],
            OutputBindings = [new Entity.TaskOutputBinding { TensorName = "y", PayloadType = InferencePayloadType.Json }]
        };
        data.Tasks.Add(legacy);
        data.RequestTemplates.Add(TemplateStore.ConvertLegacy(legacy, key.Id));
        await data.SaveChangesAsync(ct);
        data.ChangeTracker.Clear();
        return id;
    }

    // This SQL-only fixture imports an existing template without a storage emulator.
    private sealed class ModelEstimator(Guid template) : ITaskResourceEstimator
    {
        private int _calls;
        internal int Calls => Volatile.Read(ref _calls);

        public Task<TaskResourceRequirementsDto> EstimateAsync(string ownerId, TaskType taskType,
            IEnumerable<string?> artifactUris, TaskResourceRequirementsDto? requested, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Require(ownerId == Owner && taskType == TaskType.Inference && requested == null &&
                ArtifactReference.TryParse(artifactUris.Single(), out var file) &&
                file.TaskId == template && file.FileType == TaskUploadFileType.Model);
            Interlocked.Increment(ref _calls);
            return Task.FromResult(new TaskResourceRequirementsDto { WorkloadRamBytes = GiB, RamBytes = GiB });
        }
    }

    private static WebApplication Host(TestDatabase db, ModelEstimator estimator)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Testing", ContentRootPath = AppContext.BaseDirectory, Args = []
        });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddConfiguration(db.Settings);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:Key"] = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
            ["Frontend:NetworkStatsOrigins:0"] = "https://tests.invalid",
            ["Inference:MaxBodyMiB"] = "2", ["Inference:MaxWaiters"] = "4", ["Inference:MaxWaitSeconds"] = "12",
            ["Inference:MaxBinaryFiles"] = "8", ["Inference:MaxQueuedPerTask"] = "4096",
            ["Inference:MaxConcurrentRequests"] = "12"
        });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
        var services = builder.Services;
        services.AddSessionAuthentication();
        services.AddAuthorization();
        services.AddScoped(_ => db.Open());
        services.AddSingleton<TimeProvider>(db.Clock);
        services.AddSingleton<DispatchWakeup>();
        services.AddScoped(sp => db.Service(sp.GetRequiredService<AppDbContext>()));
        services.AddSingleton(new BlobServiceClient("UseDevelopmentStorage=true"));
        services.AddSingleton(Options.Create(new AzureStorageOptions()));
        services.AddSingleton<TaskArtifactStorage>();
        services.AddSingleton<ITaskResourceEstimator>(estimator);
        services.AddSingleton(Options.Create(new RateCard()));
        services.AddSingleton(Options.Create(new LanguageOptions { MetadataCacheEntries = 8 }));
        services.AddSingleton<HubClient>();
        services.AddSingleton<ModelCatalog>();
        services.AddSingleton<RecentRoutes>();
        services.AddScoped<AdapterStorage>();
        services.AddScoped<LanguageStore>();
        services.AddScoped<LanguageTaskHandler>();
        services.AddInference(builder.Configuration);
        services.AddProgrammaticAccess(builder.Configuration);
        services.AddOpenAiCompatibility(builder.Configuration);
        var app = builder.Build();
        app.UseRouting();
        app.UseCors();
        app.UseRateLimiter();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapProgrammaticAccess();
        return app;
    }

    private static ModelRun Batch(int count, int start = 0) => new(Version: 1, MaxCostUsd: 1m,
        Items: Enumerable.Range(start, count).Select(i => new Dictionary<string, JsonElement>
        {
            ["x"] = JsonSerializer.SerializeToElement(new[] { i })
        }).ToArray());

    private sealed class Client(HttpClient http, Guid template, string secret, CancellationToken ct)
    {
        private readonly Guid _template = template;
        internal readonly string Signature = $"/v1/templates/{template}";
        internal readonly string Runs = $"/v1/templates/{template}/runs";

        private async Task<HttpResponseMessage> SendAsync(string path, string? key, ModelRun? body = null,
            string? replay = null, bool legacyHeader = false)
        {
            using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, path);
            if (key != null)
            {
                if (legacyHeader) request.Headers.Add("X-Api-Key", key);
                else request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            }
            if (replay != null) request.Headers.Add("Idempotency-Key", replay);
            if (body != null) request.Content = JsonContent.Create(body);
            return await http.SendAsync(request, ct);
        }

        internal async Task RejectAsync(string path, HttpStatusCode expected, string? key, ModelRun? body = null,
            string? replay = null, bool legacyHeader = false)
        {
            using var response = await SendAsync(path, key, body, replay, legacyHeader);
            Require(response.StatusCode == expected, $"Expected {expected} at {path}, got {response.StatusCode}.");
        }

        internal async Task<AcceptedRun> StartAsync(ModelRun input, string replay)
        {
            using var response = await SendAsync(Runs, secret, input, replay);
            Require(response.StatusCode == HttpStatusCode.Accepted && response.Headers.CacheControl?.NoStore == true,
                $"Expected 202 for a template run, got {response.StatusCode}.");
            var run = Present(await response.Content.ReadFromJsonAsync<AcceptedRun>(ct));
            Require(run.TemplateId == _template && run.TemplateVersion == 1 && run.TaskId != _template && run.TaskId != Guid.Empty &&
                run.Synthetic && run.Location == $"/v1/runs/{run.TaskId}" && response.Headers.Location?.OriginalString == run.Location);
            return run;
        }

        internal async Task CancelAsync(AcceptedRun run)
        {
            using var response = await SendAsync(run.Location + "/cancel", secret, new ModelRun());
            Require(response.StatusCode == HttpStatusCode.OK);
            var stopped = Present(await response.Content.ReadFromJsonAsync<CancelledRunDto>(ct));
            Require(stopped.TaskId == run.TaskId && stopped is { Terminal: true, Status: "Failed" });
            Require(await ReadAsync<TaskReceiptDto>(run.Location + "/receipt") is
                { Status: TaskState.Failed, ChargedUsd: "0", ReservedUsd: "0", Lines.Count: 0 });
        }

        internal async Task<T> ReadAsync<T>(string path, bool pending = false) where T : class
        {
            using var response = await SendAsync(path, secret);
            Require(response.StatusCode == HttpStatusCode.OK && response.Headers.CacheControl?.NoStore == true,
                $"Expected 200 at {path}, got {response.StatusCode}.");
            Require(pending ? response.Headers.RetryAfter?.Delta == TimeSpan.FromSeconds(3) : response.Headers.RetryAfter == null);
            return Present(await response.Content.ReadFromJsonAsync<T>(ct));
        }
    }

    internal static async Task RunAsync(TestDatabase db)
    {
        var ct = db.Token;
        await using var data = db.Open();
        var key = NewKey();
        var other = NewKey();
        var id = await PublishAsync(data, key, other, ct);
        var estimator = new ModelEstimator(id);
        await using var app = Host(db, estimator);
        await app.StartAsync(ct);
        try
        {
            var address = new Uri(app.Urls.Single());
            Require(address.IsLoopback);
            using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
                { BaseAddress = address, Timeout = TimeSpan.FromSeconds(30) };
            var api = new Client(http, id, key.Key, ct);
            var input = Batch(1, 1);
            await api.RejectAsync(api.Runs, HttpStatusCode.Unauthorized, null, input);
            await api.RejectAsync(api.Runs, HttpStatusCode.Unauthorized, key.Key.ToUpperInvariant(), input);
            await api.RejectAsync(api.Runs, HttpStatusCode.Unauthorized, key.Key, input, legacyHeader: true);
            await api.RejectAsync(api.Runs, HttpStatusCode.NotFound, other.Key, input);
            await api.RejectAsync(api.Signature, HttpStatusCode.NotFound, other.Key);
            var signature = await api.ReadAsync<TemplateSignatureDto>(api.Signature);
            Require(signature.Id == id && signature is { Source: "onnx", Version: 1, MaxItems: MaxItems } &&
                signature.Inputs.Single().Name == "x" && signature.Outputs.Single().Name == "y");
            await api.RejectAsync(api.Runs, HttpStatusCode.UnprocessableEntity, key.Key, Batch(MaxItems + 1));
            Require(estimator.Calls == 0);
            await api.RejectAsync(api.Runs, HttpStatusCode.PaymentRequired, key.Key, input with { MaxCostUsd = .000001m });

            var run = await api.StartAsync(input, "fixed");
            Require(run is { Status: TaskState.Pending, Replayed: false });
            var replay = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => api.StartAsync(input, "fixed")));
            Require(replay.All(r => r == (run with { Replayed = true })));
            var another = Batch(1, 8);
            var race = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => api.StartAsync(another, "new")));
            Require(race.Select(r => r.TaskId).Distinct().Single() != run.TaskId && race.Count(r => !r.Replayed) == 1);
            await api.RejectAsync(api.Runs, HttpStatusCode.Conflict, key.Key, Batch(1, 2), "fixed");
            await api.RejectAsync(api.Runs, HttpStatusCode.Conflict, key.Key, input with { MaxCostUsd = .10m }, "fixed");
            foreach (var suffix in new[] { "", "/receipt", "/topology" })
                await api.RejectAsync(run.Location + suffix, HttpStatusCode.NotFound, other.Key);
            await api.RejectAsync(run.Location + "/cancel", HttpStatusCode.NotFound, other.Key, new ModelRun());
            await api.CancelAsync(race[0]);
            Console.WriteLine("PASS template binding, bearer-only access, six replays, six racing calls and changed input.");

            await VerifyBatchesAsync(db, data, api, key.Key);
            await api.CancelAsync(run);
            var completed = await api.StartAsync(Batch(1), "batch-1");
            Require(completed is { Status: TaskState.Completed, Replayed: true });
            await api.RejectAsync(completed.Location, HttpStatusCode.NotFound, other.Key);
            Require(await data.ApiKeys.Where(a => a.Id == key.Id && a.UserId == Owner && a.IsActive)
                .ExecuteUpdateAsync(x => x.SetProperty(a => a.IsActive, false), ct) == 1);
            await api.RejectAsync(completed.Location, HttpStatusCode.Unauthorized, key.Key);
            await api.RejectAsync(api.Runs, HttpStatusCode.Unauthorized, key.Key, input, "fixed");
            Require(await RunCount(data, Owner, key.Id, id, ct) == 4);
            Require(estimator.Calls == 1);
            Console.WriteLine("PASS four separate SQL tasks, one model inspection, key isolation and immediate revocation.");
        }
        finally { await app.StopAsync(CancellationToken.None); }
    }

    private static async Task VerifyBatchesAsync(TestDatabase db, AppDbContext data, Client api, string key)
    {
        int? postCommands = null, replayCommands = null, evidenceCommands = null, pageCommands = null;
        foreach (var count in new[] { 1, MaxItems })
        {
            var idempotency = $"batch-{count}";
            var body = Batch(count);
            db.Sql.Reset();
            var job = await api.StartAsync(body, idempotency);
            var commands = db.Sql.Statements;
            postCommands ??= commands.Length;
            Require(job is { Status: TaskState.Pending, Replayed: false } && commands.Length == postCommands &&
                commands.Length <= 18 && commands.Count(q => q.Contains("INSERT INTO [Subtasks]")) == 1 &&
                commands.Count(q => q.Contains("INSERT INTO [TaskItems]")) == 1);
            db.Sql.Reset();
            var duplicate = await api.StartAsync(body, idempotency);
            replayCommands ??= db.Sql.Statements.Length;
            Require(duplicate == (job with { Replayed = true }) && db.Sql.Statements.Length == replayCommands &&
                !db.Sql.Statements.Any(q => q.Contains("INSERT INTO")));
            if (count > 1)
                await api.RejectAsync(api.Runs, HttpStatusCode.Conflict, key, Batch(count - 1), idempotency);

            db.Sql.Reset();
            var pending = await api.ReadAsync<RunResultsDto>(job.Location, pending: true);
            Require(pending.TaskId == job.TaskId && pending is { Terminal: false, ChargedUsd: null, Items.Count: 0 });
            var hold = await api.ReadAsync<TaskReceiptDto>(job.Location + "/receipt");
            Require(hold.ItemCount == count && hold.TemplateId == job.TemplateId && hold.ReservedUsd == job.MaximumUsd &&
                hold is { Version: 1, TransfersBilled: false, ChargedUsd: "0", Lines.Count: 0 });
            var graph = await api.ReadAsync<TaskTopologyDto>(job.Location + "/topology");
            evidenceCommands ??= db.Sql.Statements.Length;
            Require(db.Sql.Statements.Length == evidenceCommands);
            Require(graph.TaskId == job.TaskId && graph.Nodes.Count == count && graph.Devices == 0 &&
                graph.Nodes.Select(n => n.SubtaskId).Distinct().Count() == count &&
                graph.Nodes.Select(n => n.ItemIndex).SequenceEqual(Enumerable.Range(0, count)) &&
                graph.Nodes.All(n => n.ItemCount == count && n.Pc == null && n.Status == SubtaskStatus.Pending));
            if (count == 1) await CompleteAsync(db, data, api, job, graph.Nodes.Single().SubtaskId);
            else await SeedPageResultsAsync(data, job.TaskId, db.Token);

            int offset = 0, pages = 0;
            do
            {
                db.Sql.Reset();
                if (offset == 0) db.Sql.CaptureSelectTag = "ProgrammaticAccess.ResultsPage";
                var page = await api.ReadAsync<RunResultsDto>($"{job.Location}?offset={offset}");
                var queries = db.Sql.Statements;
                pageCommands ??= queries.Length;
                Require(queries.Length == pageCommands && queries.Count(q => q.Contains("ProgrammaticAccess.Ticket")) == 1 &&
                    queries.Count(q => q.Contains("ProgrammaticAccess.ResultsPage")) == 1 &&
                    queries.All(q => !q.Contains("[Params]") && !q.Contains("[ExecutionSpecJson]")));
                if (offset == 0) await db.Sql.InspectPlanAsync($"ONNX results {count}", data, db.Token);
                Require(page.TaskId == job.TaskId && page.TemplateId == job.TemplateId && page.TemplateVersion == 1 &&
                    page is { Status: TaskState.Completed, Terminal: true, Synthetic: true } &&
                    page.Items.Count == Math.Min(32, count - offset));
                foreach (var item in page.Items)
                {
                    Require(item.Index == offset && item.Outputs.Count == 1 &&
                        item.Outputs["y"][0].GetInt32() == item.Index + 4);
                    offset++;
                }
                int? expectedNext = offset < count ? offset : null;
                Require(page.Next == expectedNext);
                pages++;
            } while (offset < count);
            await api.RejectAsync(job.Location + "?offset=-1", HttpStatusCode.BadRequest, key);
            var replay = await api.StartAsync(body, idempotency);
            Require(replay == (job with { Replayed = true, Status = TaskState.Completed }));
            var stable = await api.ReadAsync<TaskTopologyDto>(job.Location + "/topology");
            Require(stable.Nodes.Select(n => n.SubtaskId).SequenceEqual(graph.Nodes.Select(n => n.SubtaskId)));
            if (count == 1) Require(stable.Devices == 1 && stable.Nodes.Single() is
                { Pc: not null, Status: SubtaskStatus.Completed, Attempt: 1 });
            Console.WriteLine($"PASS ONNX batch of {count}, POST {postCommands} SQL ({commands.Count(q => q.Contains("OPENJSON("))} OPENJSON), " +
                $"replay {replayCommands} SQL, pending+receipt+topology {evidenceCommands} SQL, " +
                $"ordered result pages {pages} at {pageCommands} SQL each.");
        }
    }

    private static async Task CompleteAsync(TestDatabase db, AppDbContext data, Client api, AcceptedRun job, Guid subtask)
    {
        var ct = db.Token;
        var worker = Present(await db.Registry(data).JoinAsync(Provider, "onnx-worker", "local-onnx", new HardwareCapabilitiesDto
        {
            ProtocolVersion = 2, ExecutionProvider = "cpu", AvailableRamBytes = 4 * GiB, TotalRamBytes = 8 * GiB,
            AvailableDiskBytes = 8 * GiB, TotalDiskBytes = 64 * GiB, MaxConcurrentTasks = 1, CpuEstimatedTops = 4
        }, ct));
        var dispatcher = db.Service(data);
        var grant = Present(await dispatcher.AcceptSubtaskAsync(subtask, Provider, worker.Id, ct));
        var lease = new WorkerLease(subtask, grant.LeaseId, worker.Id, Provider, grant.ConnectionId);
        db.Clock.Advance(3);
        var result = new SubmitResultDto
        {
            SubtaskId = subtask, LeaseId = lease.LeaseId, CompletedAtUtc = db.Clock.GetUtcNow(),
            Metrics = new ExecutionMetricsDto { Device = "cpu", ComputeSeconds = 2, DurationSeconds = 3, WorkingBytes = GiB },
            Outputs = new[] { new Tensor("y", "Json", "[4]") }
        };
        Require(await dispatcher.CompleteSubtaskAsync(lease, result, ct) is { TaskCompleted: true, Replay: false });
        Require(await dispatcher.CompleteSubtaskAsync(lease, result, ct) is { Replay: true });
        var receipt = await api.ReadAsync<TaskReceiptDto>(job.Location + "/receipt");
        var line = receipt.Lines.Single();
        Require(receipt is { Status: TaskState.Completed, ReservedUsd: "0", TransfersBilled: false } &&
            line.SubtaskId == subtask && line is { Engine: "cpu", ActiveSeconds: 2, RamBytes: GiB } &&
            line.ChargedUsd == job.MaximumUsd && receipt.ChargedUsd == line.ChargedUsd &&
            line.ProviderUsd == receipt.ProviderUsd && decimal.Parse(receipt.ProviderUsd, CultureInfo.InvariantCulture) > 0);
        Console.WriteLine("PASS one ONNX worker lease, metered SQL settlement, receipt and delivery replay.");
    }

    // Exercise every page boundary without simulating 1,024 separate provider sessions. Each
    // synthetic output encodes its original position, so a reordered or skipped row is visible.
    private static async Task SeedPageResultsAsync(AppDbContext data, Guid task, CancellationToken ct)
    {
        const string prefix = """{"outputs":[{"tensorName":"y","payloadType":"Json","payload":"[""";
        const string suffix = """]"}]}""";
        var changed = await data.Subtasks.Where(s => s.TaskId == task && s.Task.UserId == Owner &&
                s.Status == SubtaskStatus.Pending)
            .ExecuteUpdateAsync(setters => setters.SetProperty(s => s.Status, SubtaskStatus.Completed)
                .SetProperty(s => s.ResultsJson, s => prefix + (s.ShardIndex + 4).ToString() + suffix), ct);
        Require(changed == MaxItems);
        Require(await data.Tasks.Where(t => t.Id == task && t.UserId == Owner && t.Status == TaskState.Pending)
            .ExecuteUpdateAsync(setters => setters.SetProperty(t => t.Status, TaskState.Completed), ct) == 1);
    }
}
