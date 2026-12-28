using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using InfiniteGPU.Backend.Features.Artifacts.Application;
using InfiniteGPU.Backend.Features.Artifacts.Domain;
using InfiniteGPU.Backend.Features.Delegation.Infrastructure;
using InfiniteGPU.Backend.Features.Finance.Infrastructure;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Tasks.Commands;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using RegionTask = InfiniteGPU.Backend.Features.Tasks.Endpoints.TaskEndpoints.CreateTaskRequest;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private static readonly JsonSerializerOptions RegionJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private sealed class RegionBlobHeaders : HttpMessageHandler
    {
        internal long ReturnBytes = 33;
        internal string? SourceState;
        internal string? OutputState;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Require(request.Method == HttpMethod.Head && request.RequestUri?.IsLoopback == true);
            var path = request.RequestUri!.AbsolutePath;
            var response = new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request };
            var state = path.Contains("/source/", StringComparison.Ordinal) ? SourceState : OutputState;
            if (state != "unversioned") response.Headers.ETag = new(state == "changed" ? "\"2\"" : "\"1\"");
            if (state == "expired") response.Headers.TryAddWithoutValidation("x-ms-expiry-time",
                DateTimeOffset.UtcNow.AddMinutes(-1).ToString("R", CultureInfo.InvariantCulture));
            if (state == "deleted") response.StatusCode = HttpStatusCode.NotFound;
            response.Content.Headers.ContentLength = path.EndsWith(".onnx", StringComparison.Ordinal) ? 64 :
                path.Contains("/source/", StringComparison.Ordinal) ? 32 : state == "resized" ? ReturnBytes + 1 : ReturnBytes;
            response.Headers.TryAddWithoutValidation("x-ms-blob-type", "BlockBlob");
            return Task.FromResult(response);
        }
    }

    private static RegionTask NewRegion()
    {
        var id = Guid.NewGuid();
        var job = Guid.NewGuid();
        return new RegionTask
        {
            TaskId = id, InitialSubtaskId = job, Name = "ONNX region", Type = TaskType.Inference,
            ModelUrl = ArtifactReference.Create(id, job, TaskUploadFileType.Model, "model", "onnx"),
            Inference = new CreateTaskCommand.InferenceParameters
            {
                Bindings = [new("x", InferencePayloadType.Binary, null,
                    ArtifactReference.Create(id, job, TaskUploadFileType.Input, "x", "npy"))],
                Outputs = [new("y", InferencePayloadType.Binary, "npy")]
            }
        };
    }

    private static JsonNode ForceRegionDevice(RegionSubmission<RegionTask> command, string field)
    {
        var payload = JsonSerializer.SerializeToNode(command, JsonSerializerOptions.Web)!;
        payload["task"]!["resources"] = new JsonObject
        {
            [field] = field == "videoMemoryBytes" ? JsonValue.Create(GiB) : JsonValue.Create(true)
        };
        return payload;
    }

    private static RegionWorkload RegionHint(long operations = 1024) => new(operations, 32, 1, true)
    {
        Phase = "inference", InputSha256 = new string('b', 64),
        Sources = new(new string('e', 64), [new string('a', 64)])
    };

    internal async Task RegionSessionsAsync()
    {
        CheckRegionReleases();
        await SeedAsync();
        await using var db = database.Open();
        Require(await db.Users.ExecuteUpdateAsync(s => s.SetProperty(u => u.SecurityStamp, InitialStamp), _ct) == 5);
        using var fixture = new RegionBlobHeaders();
        var journal = new ApiJournal();
        using var transport = new HttpClientTransport(fixture);
        var model = db.Model;
        await using var app = await StartHostAsync(new FakeGateway(), true,
            configure: cfg =>
            {
                // The next quote must be refused before the expiry sweep clears this first group.
                cfg["Pricing:Quotes:RegionQuotesPerOwner"] = "21";
                cfg["TaskLimits:Python:MaxCalls"] = "8192";
                cfg["TaskLimits:Python:MaxOperations"] = "2097152";
                cfg["Pricing:GpuMultiplier"] = "2";
                cfg["Pricing:NpuMultiplier"] = "3";
            }, replace: services =>
        {
            services.ConfigureDbContext<AppDbContext>(o => o.UseModel(model));
            services.AddSingleton<ILoggerProvider>(journal);
            // The quote, artifact authorizations and explicit lease sweeps must share one clock.
            services.AddSingleton<TimeProvider>(database.Clock);
            // The test drives grants explicitly, including attempts by unsuitable live devices.
            services.Remove(services.Single(s => s.ImplementationType == typeof(DispatchWorker)));
            services.RemoveAll<BlobServiceClient>();
            services.AddSingleton(new BlobServiceClient("UseDevelopmentStorage=true", new BlobClientOptions { Transport = transport }));
        });
        using var http = HostClient(app);
        var token = Jwt(app, Requester);
        var other = Jwt(app, Other);
        const string network = "/api/tasks/";
        var limits = new RegionQuoteRequest(2, 256, 300, new string('a', 64)) { MaxOperations = 2 };
        try
        {
            await CheckPostAsync(network + "region-quote", limits, HttpStatusCode.Unauthorized, null);
            const string privateMarker = "sample@example.invalid/prompt/weights.safetensors?sig=fake-proof";
            await CheckPostAsync(network + "region-quote", limits with { ScopeSha256 = privateMarker },
                HttpStatusCode.UnprocessableEntity, token);
            await CheckPostAsync(network + "region-quote", limits with { MaxCalls = 0 }, HttpStatusCode.UnprocessableEntity, token);
            await CheckPostAsync(network + "region-quote", limits with { MaxOperations = 0 }, HttpStatusCode.UnprocessableEntity, token);
            await CheckPostAsync(network + "region-quote", limits with { MaxCalls = 8193, MaxOperations = null },
                HttpStatusCode.UnprocessableEntity, token);
            await CheckPostAsync(network + "region-quote", limits with { MaxOperations = 2097153 }, HttpStatusCode.UnprocessableEntity, token);
            using (var response = await HostRequestAsync(http, network + "region-quote", token,
                limits with { MaxCalls = null, MaxOperations = null }))
            {
                Require(response.IsSuccessStatusCode);
                var configured = Present(await response.Content.ReadFromJsonAsync<RegionQuoteDto>(_ct));
                Require(configured is { MaxCalls: 8192, MaxOperations: 2097152 } &&
                    decimal.Parse(configured.UnitPriceUsd, CultureInfo.InvariantCulture) * configured.MaxCalls ==
                    decimal.Parse(configured.MaximumUsd, CultureInfo.InvariantCulture));
                await CheckPostAsync(network + "region-close", new RegionCloseRequest(configured.QuoteId),
                    HttpStatusCode.NoContent, token);
                Console.WriteLine("PASS configured Python quota 8192 calls, 2097152 operations, exact ceiling and no charge.");
            }
            await CheckPostAsync(network + "region-quote", limits with { DurationSeconds = 601 }, HttpStatusCode.UnprocessableEntity, token);
            await CheckPostAsync(network + "region-quote", limits with { MaxTransferBytes = (2L << 30) + 1 }, HttpStatusCode.UnprocessableEntity, token);
            await CheckPostAsync(network + "region-quote", limits with { MaxTransferBytes = long.MaxValue }, HttpStatusCode.UnprocessableEntity, token);
            foreach (var field in new[] { "requiresGpu", "requiresNpu", "automatic" })
            {
                var old = JsonSerializer.SerializeToNode(limits, JsonSerializerOptions.Web)!;
                old[field] = true;
                await CheckPostAsync(network + "region-quote", old, HttpStatusCode.BadRequest, token);
            }
            await using var scope = app.Services.CreateAsyncScope();
            var verifier = scope.ServiceProvider.GetRequiredService<IProviderArtifactVerifier>();
            var service = database.Service(db, artifacts: verifier);
            var provider = await ConnectAsync(db, "region-network");
            var personal = await ConnectAsync(db, "region-local", Requester);
            foreach (var (path, target) in new[] { (network, RunTarget.Network), ("/api/personal/tasks/", RunTarget.Personal),
                         ("/api/mixed/tasks/", RunTarget.Mixed) })
            {
                LiveWorkers.Register(target == RunTarget.Network ? provider : personal);
                await SetBalanceAsync(db, 100m);
                var quote = await QuoteAsync(path);
                var maximum = decimal.Parse(quote.MaximumUsd, CultureInfo.InvariantCulture);
                var unit = decimal.Parse(quote.UnitPriceUsd, CultureInfo.InvariantCulture);
                Require(quote is { MaxCalls: 2, MaxOperations: 2 } && quote.ReuseSources && quote.Target == target && quote.ScopeSha256 == limits.ScopeSha256 &&
                    (maximum == 0) == (target == RunTarget.Personal) && unit * 2 == maximum);
                Require((await FinancialStateAsync(db)).Reserved == 0);
                var first = new RegionSubmission<RegionTask>(quote.QuoteId, 1, 32, NewRegion(), RegionHint());
                await CheckPostAsync(path + "region", new
                {
                    first.QuoteId, first.Sequence, first.MaxOutputBytes, Task = (object?)null, first.Workload
                }, HttpStatusCode.BadRequest, token);
                await CheckPostAsync(path + "region", first with { Workload = new(1, 32, 1, true) }, HttpStatusCode.UnprocessableEntity, token);
                var second = first with { Sequence = 2, Task = NewRegion() };
                var close = new RegionCloseRequest(quote.QuoteId);
                await CheckPostAsync(path + "region", first, HttpStatusCode.Conflict, other);
                await CheckPostAsync(path + "region", second, HttpStatusCode.Conflict, token);
                await CheckPostAsync(path + "region", first with { MaxOutputBytes = 161 }, HttpStatusCode.UnprocessableEntity, token);
                await CheckPostAsync(path + "region", first with { Task = first.Task with { FillBindingsViaApi = true } }, HttpStatusCode.BadRequest, token);
                await CheckPostAsync(path + "region", ForceRegionDevice(first, "videoMemoryBytes"), HttpStatusCode.BadRequest, token);
                // A region has exactly one workload, bound to its session. A direct graph
                // estimate must never shadow the authorized arithmetic or phase.
                await CheckPostAsync(path + "region", first with { Task = first.Task with
                {
                    Resources = new() { KernelProfile = KernelProfileDto.WithWork(null, new(1, 4, 1, new(1, 0, 0, 0, 0))) }
                } }, HttpStatusCode.BadRequest, token);
                var tensors = Present(first.Task.Inference);
                var extra = ArtifactReference.Create(first.Task.TaskId, first.Task.InitialSubtaskId!.Value,
                    TaskUploadFileType.CheckpointShard, "private", "safetensors");
                var script = ArtifactReference.Create(first.Task.TaskId, first.Task.InitialSubtaskId!.Value,
                    TaskUploadFileType.Model, "model", "py");
                foreach (var untrusted in new[]
                {
                    first.Task with { OptimizerModelUrl = extra },
                    first.Task with { CheckpointUrl = extra },
                    first.Task with { EvalModelUrl = extra },
                    first.Task with { ModelUrl = script },
                    first.Task with { Inference = tensors with { Bindings = [tensors.Bindings[0] with { FileUrl = extra }] } },
                    first.Task with { Inference = tensors with { Bindings = [tensors.Bindings[0] with { Payload = "inline" }] } }
                })
                    await CheckPostAsync(path + "region", first with { Task = untrusted }, HttpStatusCode.BadRequest, token);
                Require((await FinancialStateAsync(db)).Reserved == 0);
                Console.WriteLine($"PASS region {target} rejects script, optimizer, checkpoint, unrelated weights and inline input before hold.");
                if (target == RunTarget.Network)
                {
                    // A logical program may be wider, but every individual physical grant
                    // must remain within the original SignalR and artifact limits.
                    var names = Enumerable.Range(0, RegionSourceDigests.MaximumPorts + 1)
                        .Select(i => "t" + i.ToString(CultureInfo.InvariantCulture)).ToArray();
                    var inference = Present(first.Task.Inference);
                    var excessInputs = inference with
                    {
                        Bindings = names.Select(name => inference.Bindings[0] with
                        {
                            TensorName = name,
                            FileUrl = ArtifactReference.Create(first.Task.TaskId, first.Task.InitialSubtaskId!.Value,
                                TaskUploadFileType.Input, name, "npy")
                        }).ToArray()
                    };
                    var excessOutputs = inference with
                    {
                        Outputs = names.Select(name => inference.Outputs[0] with { TensorName = name }).ToArray()
                    };
                    foreach (var ports in new[] { excessInputs, excessOutputs })
                        await CheckPostAsync(path + "region", first with { Task = first.Task with { Inference = ports } },
                            HttpStatusCode.BadRequest, token);
                    var prior = Present(await RegionStore.Find(db, Requester, target, Guid.Parse(quote.QuoteId), _ct));
                    Require(prior is { Sequence: 0, RemainingBytes: 256, RemainingOperations: 2, ReservedUsd: 0 });
                    Console.WriteLine("PASS oversized physical region inputs and outputs refused without reservation.");
                    await CheckPostAsync("/api/mixed/tasks/region", first, HttpStatusCode.Conflict, token);
                    await SetBalanceAsync(db, maximum - SmallestUsd);
                    await CheckPostAsync(path + "region", first, HttpStatusCode.PaymentRequired, token);
                }
                await SetBalanceAsync(db, maximum);
                await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => CheckPostAsync(path + "region", first, HttpStatusCode.Created, token)));
                await CheckPostAsync(path + "region", first with { MaxOutputBytes = 31 }, HttpStatusCode.Conflict, token);
                await CheckPostAsync(path + "region", first with { Task = NewRegion() }, HttpStatusCode.Conflict, token);
                await CheckPostAsync(path + "region", second, HttpStatusCode.Conflict, token);
                var state = Present(await RegionStore.Find(db, Requester, target, Guid.Parse(quote.QuoteId), _ct));
                Require(state.Sequence == 1 && state.RemainingOperations == 1 && state.RemainingBytes == 128 && state.ReservedUsd == unit);
                var cpuPrice = target == RunTarget.Personal ? 0m :
                    app.Services.GetRequiredService<IOptions<RateCard>>().Value.Compute(1, GiB, 0, false, false).Maximum;
                Require((await FinancialStateAsync(db)).Reserved == cpuPrice + unit &&
                    Present(await FinanceQueries.WalletByOwner(db, Requester, _ct)).Available == maximum - cpuPrice - unit);
                var worker = target == RunTarget.Network ? provider : personal;
                var work = first.Task.InitialSubtaskId!.Value;
                var grant = Present(await service.AcceptSubtaskAsync(work, worker.ProviderId, worker.Id, _ct));
                Require(grant.Subtask.Task.Personal == (target == RunTarget.Personal) &&
                    grant.Subtask.Task.Mixed == (target == RunTarget.Mixed));
                Advance(2);
                var lease = Lease(grant);
                var file = ArtifactReference.Create(first.Task.TaskId, work, TaskUploadFileType.Output, "y", "npy");
                var digest = new string('b', 64);
                var output = TensorFileResult.Create("y", file, digest, "Binary", "npy");
                var result = Result(lease, 1, "cpu", 0.05, new[] { output });
                fixture.ReturnBytes = 33;
                Require(await service.CompleteSubtaskAsync(lease, result, _ct) == null);
                fixture.ReturnBytes = 32;
                var lied = new { tensorName = "y", payloadType = "Binary", format = "npy", bytes = 1, fileUrl = file, sha256 = digest };
                Require(await service.CompleteSubtaskAsync(lease, Result(lease, 1, "cpu", 0.05, new[] { lied }), _ct) == null);
                ProviderArtifact[] pair = [
                    new(new(first.Task.TaskId, work, TaskUploadFileType.Output, "a", "npy"), null),
                    new(new(first.Task.TaskId, work, TaskUploadFileType.Output, "b", "npy"), null)];
                Require(!await verifier.VerifyBoundedAsync(Requester, lease.LeaseId, pair, 63, _ct));
                Require(await verifier.VerifyBoundedAsync(Requester, lease.LeaseId, pair, 64, _ct));
                Require(Present(await service.CompleteSubtaskAsync(lease, result, _ct)).TaskCompleted);
                Require(Present(await service.CompleteSubtaskAsync(lease, result, _ct)).Replay);
                using var results = await HostRequestAsync(http, network + first.Task.TaskId + "/results", token);
                Require(results.StatusCode == HttpStatusCode.OK);
                var files = await results.Content.ReadFromJsonAsync<JsonElement>(_ct);
                Require(files.GetArrayLength() == 1 && files[0].GetProperty("fileUrl").GetString() == file &&
                    files[0].GetProperty("sha256").GetString() == digest && files[0].GetProperty("format").GetString() == "npy");
                Require((await FinancialStateAsync(db)).Reserved == unit);
                await CheckPostAsync(path + "region", second with { MaxOutputBytes = 33 }, HttpStatusCode.UnprocessableEntity, token);
                await CheckPostAsync(path + "region", second with { Workload = RegionHint() with { Steps = 2 } },
                    HttpStatusCode.UnprocessableEntity, token);
                await CheckPostAsync(path + "region", second, HttpStatusCode.Created, token);
                await CheckPostAsync(path + "region", second, HttpStatusCode.Created, token);
                state = Present(await RegionStore.Find(db, Requester, target, Guid.Parse(quote.QuoteId), _ct));
                Require(state is { Sequence: 2, RemainingOperations: 0, RemainingBytes: 0 });
                Console.WriteLine($"PASS region {target}, exact cumulative operation budget across retries.");
                await CheckPostAsync(path + "region", second with { Sequence = 3 }, HttpStatusCode.Conflict, token);
                await CheckPostAsync(path + "region-close", close, HttpStatusCode.NotFound, other);
                await CheckPostAsync(path + "region-close", close, HttpStatusCode.NoContent, token);
                await CheckPostAsync(path + "region-close", close, HttpStatusCode.NoContent, token);
                Require((await FinancialStateAsync(db)).Reserved == 0);
                await CheckPostAsync(path + "region", second, HttpStatusCode.Conflict, token);
                LiveWorkers.Remove(target == RunTarget.Network ? provider : personal);
                Console.WriteLine($"PASS region {target}, exact hold, replay, billed once, bounded return, close.");
            }
            fixture.ReturnBytes = 32;
            await CheckRegionAcceleratorsAsync(db, service, http, token, other);
            await CheckAutomaticRegionsAsync(db, service, http, token, app.Services.GetRequiredService<IOptions<RateCard>>().Value,
                fixture, scope.ServiceProvider.GetRequiredService<ITaskUploadUrlService>(), other);
            await SetBalanceAsync(db, 100m);
            await CheckPortableRegionAsync(db, service, http, token);
            await CheckLogicalPhasesAsync(db, service, http, token, other, app.Services.GetRequiredService<IOptions<RateCard>>().Value);
            LiveWorkers.Register(provider);
            var cancelled = new RegionSubmission<RegionTask>((await QuoteAsync(network)).QuoteId, 1, 32, NewRegion(), RegionHint());
            await CheckPostAsync(network + "region", cancelled, HttpStatusCode.Created, token);
            await CheckPostAsync(network + cancelled.Task.TaskId + "/cancel", new { }, HttpStatusCode.OK, token);
            Require((await FinancialStateAsync(db)).Reserved == 0);
            var expired = cancelled with { QuoteId = (await QuoteAsync(network)).QuoteId, Task = NewRegion() };
            await CheckPostAsync(network + "region", expired, HttpStatusCode.Created, token);
            await CheckPostAsync(network + "region-quote", limits, HttpStatusCode.TooManyRequests, token);
            Require((await FinancialStateAsync(db)).Reserved > 0);
            Advance(600);
            Require(await service.AcceptSubtaskAsync(expired.Task.InitialSubtaskId!.Value, provider.ProviderId, provider.Id, _ct) == null);
            var language = app.Services.GetRequiredService<IOptions<InfiniteGPU.Backend.Features.Language.Domain.LanguageOptions>>();
            var store = new DispatchStore(db, database.Clock, database.Options, language);
            // The requester fills its 21-quote allowance. Four additional, uncharged
            // quotes belong to the separate account testing phase prices.
            Require(await store.ExpireRegionsAsync(_ct) == _limits.BatchSize);
            Require(await store.ExpireRegionsAsync(_ct) == 25 - _limits.BatchSize);
            Require(await store.ExpireRegionsAsync(_ct) == 0);
            Require((await FinancialStateAsync(db)).Reserved == 0);
            await CheckPostAsync(network + "region", expired, HttpStatusCode.Conflict, token);
            Console.WriteLine("PASS task cancellation and expiration release current and unused region holds.");
            LiveWorkers.Remove(provider);
            await CheckRegionSweepAsync(language);
            await PrivateDirectRegionsAsync(db, service, http, token);
            await CheckPhoneRecoveryAsync(db, service, verifier, http, token,
                fixture, scope.ServiceProvider.GetRequiredService<ITaskUploadUrlService>());
            await CheckPortablePhasesAsync(db, service, http, token);
            // Faults advance SQL time by a complete lease. Run them after checking the exact initial quota.
            foreach (bool training in new[] { false, true })
                await CheckOfflineOwnerAsync(db, service, http, token, limits with { TrainingPhases = training });
            await CheckRegionElectionAsync(db, service, http, token);
            await CheckPhaseElectionAsync(db, service, http, token, fixture, verifier);
            await CheckRegionCapacityAsync(db, service, http, token);
            journal.VerifyRegions(token, other, privateMarker, "sample@example.invalid", "weights.safetensors",
                "sig=", limits.ScopeSha256, "ONNX region", Requester, Provider);
            Console.WriteLine("PASS correlated quote, region and close events with bounded fields, status and elapsed time. No request values.");
        }
        finally { await app.StopAsync(CancellationToken.None); }

        async Task<RegionQuoteDto> QuoteAsync(string path)
        {
            using var response = await HostRequestAsync(http, path + "region-quote", token, limits);
            Require(response.IsSuccessStatusCode);
            return Present(await response.Content.ReadFromJsonAsync<RegionQuoteDto>(_ct));
        }

        async Task CheckPostAsync(string path, object payload, HttpStatusCode expected, string? auth)
        {
            using var response = await HostRequestAsync(http, path, auth, payload);
            Require(response.StatusCode == expected, $"{path} expected {expected}, received {response.StatusCode}");
        }
    }

    private async Task CheckRegionSweepAsync(IOptions<InfiniteGPU.Backend.Features.Language.Domain.LanguageOptions> language)
    {
        var trace = new SqlTrace();
        await using var db = database.Open(trace);
        var store = new DispatchStore(db, database.Clock, database.Options, language);
        int? commands = null;
        foreach (var size in new[] { 1, _limits.BatchSize })
        {
            for (int i = 0; i < size; i++)
                db.RegionSessions.Add(new Entity.RegionSession
                {
                    Id = Guid.NewGuid(), UserId = Requester, ScopeSha256 = new string('c', 64),
                    UnitPrice = "{}", MaxCalls = 1, RemainingBytes = 1, ExpiresAtUtc = Now.AddSeconds(-1)
                });
            await SaveAsync(db);
            trace.Reset();
            trace.CaptureSelectTag = "Regions.Expired";
            Require(await store.ExpireRegionsAsync(_ct) == size);
            var sql = trace.Statements;
            commands ??= sql.Length;
            Require(sql.Length == commands && sql.Length == 4 &&
                sql[0].Contains("TOP(") && sql[0].Contains("ORDER BY") && !sql[0].Contains("UnitPrice") &&
                sql[0].Contains("[ExpiresAtUtc]") && sql[0].Contains("[Id]") && sql[2].Contains("Regions.Pending"));
            await trace.InspectPlanAsync($"Region expiry {size}", db, _ct);
        }
        Console.WriteLine($"PASS bounded expiry pages, {commands} SQL commands independent of batch size.");
    }
}
