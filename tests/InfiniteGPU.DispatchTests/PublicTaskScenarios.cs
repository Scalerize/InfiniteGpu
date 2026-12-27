using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Azure.Storage.Blobs;
using InfiniteGPU.Backend.Features.Auth.Application;
using InfiniteGPU.Backend.Features.Language.Infrastructure;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Tasks.Commands;
using InfiniteGPU.Backend.Features.Tasks.Endpoints;
using InfiniteGPU.Backend.Features.Tasks.Infrastructure;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Backend.Features.Templates.Infrastructure;
using InfiniteGPU.ClusterTests;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.OnnxClusterTests;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private static readonly Func<AppDbContext, Guid, CancellationToken, Task<string?>> PublicGraphSpec =
        EF.CompileAsyncQuery((AppDbContext context, Guid taskId, CancellationToken ct) =>
            context.Subtasks.Where(s => s.TaskId == taskId).Select(s => (string?)s.ExecutionSpecJson).SingleOrDefault());

    // The test context records SQL on its own EF model. Keep this independent
    // of the request handler's compiled admission query on the web host.
    private static readonly Func<AppDbContext, Guid, CancellationToken, Task<string?>> PublicSubmissionDigest =
        EF.CompileAsyncQuery((AppDbContext context, Guid taskId, CancellationToken ct) =>
            context.Tasks.Where(t => t.Id == taskId && t.UserId == Requester)
                .Select(t => t.SubmissionSha256).SingleOrDefault());

    // Without an Azurite script, exercise admission without a storage server.
    private sealed class PublicTaskResources : ITaskResourceEstimator
    {
        public Task<TaskResourceRequirementsDto> EstimateAsync(string ownerId, TaskType type,
            IEnumerable<string?> artifacts, TaskResourceRequirementsDto? requested, CancellationToken ct)
        {
            if (type == TaskType.Train)
                return new TrainingResourcesFixture().EstimateAsync(ownerId, type, artifacts, requested, ct);
            Require(ownerId == Requester && artifacts.Count(uri => ArtifactReference.TryParse(uri, out _)) == 1);
            return Task.FromResult(new TaskResourceRequirementsDto { WorkloadRamBytes = GiB, RamBytes = GiB, DiskBytes = GiB });
        }
    }

    internal async Task PublicTasksAsync(string? azurite)
    {
        CheckMaximumHistory();
        await SeedAsync();
        var reads = new SqlTrace();
        await using var db = database.Open(reads);
        Require(await db.Users.Where(u => u.Id == Requester)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.SecurityStamp, InitialStamp), _ct) == 1);
        using var model = new TensorCheckpoint(2);
        await using var storage = azurite == null ? null : await LocalStorage.StartAsync(azurite, _ct);
        await using var app = await StartHostAsync(new FakeGateway(), true, replace: services =>
        {
            if (storage == null)
            {
                services.RemoveAll<ITaskResourceEstimator>();
                services.AddSingleton<ITaskResourceEstimator, PublicTaskResources>();
            }
            else
            {
                services.RemoveAll<BlobServiceClient>();
                services.AddSingleton(storage.CreateClient());
            }
            services.RemoveAll<HubClient>();
            services.AddSingleton(_ => new HubClient(new RepositoryFixture(model.Directory)));
            services.AddScoped<ModelCatalogReader>();
            services.RemoveAll<IModelCatalogReader>();
            services.AddScoped<IModelCatalogReader, OfflineCatalog>();
        });
        using var http = HostClient(app);
        var json = app.Services.GetRequiredService<IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>().Value.SerializerOptions;
        var jwt = Jwt(app, Requester);
        const string create = "/v1/tasks/create", upload = "/v1/tasks/upload-url", quote = "/v1/tasks/training/quote";
        const string plan = "/v1/tasks/plan";

        JsonObject Payload<T>(string source, T request)
        {
            var body = Present(JsonSerializer.SerializeToNode(request, json)).AsObject();
            body.Insert(0, "source", source);
            return body;
        }

        try
        {
            var restricted = (await IssueAsync(new CreateKey("Templates"))).Secret;
            var (keyId, _, direct) = await IssueAsync(new CreateKey("Direct", TemplatesOnly: false, Synthetic: true));
            var (otherId, _, limited) = await IssueAsync(new CreateKey("Limited", TemplatesOnly: false, MonthlyLimitUsd: .000001m));
            var train = TrainingInput(5, 1, 4, 1, true);
            var price = new TrainingQuoteRequest(train.TaskId, "onnx", 2);
            var slot = new TaskEndpoints.GenerateTaskUploadUrlRequest(train.TaskId, train.InitialSubtaskId, "model", "onnx");
            var text = new LanguageTaskRequest { TaskId = Guid.NewGuid(), Model = RepositoryFixture.Repository,
                Revision = RepositoryFixture.Revision, Prompt = "v1 v2 v3", MaxNewTokens = 4 };
            var generation = Payload("huggingface", text);

            async Task RestrictedAsync<T>(string route, T payload)
            {
                await RejectAsync(null, route, payload, HttpStatusCode.Unauthorized);
                await RejectAsync(jwt, route, payload, HttpStatusCode.Unauthorized);
                await RejectAsync(restricted, route, payload, HttpStatusCode.Forbidden);
            }

            await RestrictedAsync(create, Payload("onnx", train));
            await RestrictedAsync(upload, slot);
            await RestrictedAsync(quote, price);
            await RestrictedAsync(create, generation);
            await RestrictedAsync(plan, generation);
            await RejectAsync(direct, "/v1/tasks/language", text, HttpStatusCode.NotFound);
            await RejectAsync(direct, "/v1/tasks/language/plan", text, HttpStatusCode.NotFound);
            await RejectAsync(direct, create, JsonSerializer.SerializeToNode(text, json), HttpStatusCode.BadRequest);
            await RejectAsync(direct, create, Payload("language", text), HttpStatusCode.BadRequest);
            await RejectAsync(direct, quote, price with { Source = "language" }, HttpStatusCode.BadRequest);
            var missingType = Payload("huggingface", text);
            Require(missingType.Remove("type"));
            await RejectAsync(direct, create, missingType, HttpStatusCode.BadRequest);
            var mixed = Payload("huggingface", text);
            mixed["modelUrl"] = train.ModelUrl;
            await RejectAsync(direct, create, mixed, HttpStatusCode.BadRequest);
            foreach (var target in new JsonNode?[] { "Personal", "Mixed", 1, 2, null })
            {
                var invalid = Payload("huggingface", text);
                invalid["Target"] = target;
                await RejectAsync(direct, create, invalid, HttpStatusCode.BadRequest);
                await RejectAsync(direct, plan, invalid, HttpStatusCode.BadRequest);
            }
            foreach (var name in new[] { "personal", "mixed", "placement", "typo" })
            {
                var invalid = Payload("huggingface", text);
                invalid[name] = true;
                await RejectAsync(direct, create, invalid, HttpStatusCode.BadRequest);
            }
            await RejectAsync(direct, create, new Dictionary<string, object>
            {
                ["source"] = "huggingface", ["type"] = "Train", ["Type"] = "Inference",
                ["model"] = text.Model, ["prompt"] = text.Prompt
            }, HttpStatusCode.BadRequest);
            generation["Target"] = "Network";
            await RejectAsync(direct, upload, slot with { SubtaskId = Guid.Empty }, HttpStatusCode.BadRequest);
            await RejectAsync(direct, upload, slot with { FileType = TaskUploadFileType.Output }, HttpStatusCode.Forbidden);
            if (storage != null)
            {
                await UploadAsync(train.ModelUrl);
                await UploadAsync(train.OptimizerModelUrl);
                await UploadAsync(train.CheckpointUrl);
                await UploadAsync(train.Training.Inputs.Single().FileUrl!);
                await UploadAsync(train.Training.Outputs.Single().FileUrl!);
            }
            var legacy = train with { Training = train.Training with { MaxTrainingSteps = null, SampleCount = null } };
            await RejectAsync(direct, create, Payload("onnx", legacy), HttpStatusCode.BadRequest);
            await RejectAsync(direct, create, Payload("onnx", train), HttpStatusCode.BadRequest);
            await RejectAsync(direct, create, Payload("huggingface", text with { Type = TaskType.Train }), HttpStatusCode.BadRequest);

            var onnx = TrainingInput(1, 1, 1, 1, false);
            var inference = new TaskEndpoints.CreateTaskRequest
            {
                TaskId = onnx.TaskId, InitialSubtaskId = onnx.InitialSubtaskId, ModelUrl = onnx.ModelUrl,
                Type = TaskType.Inference, Inference = new CreateTaskCommand.InferenceParameters
                {
                    Bindings = [new("x", InferencePayloadType.Json, "[1]", null)],
                    Outputs = [new("y", InferencePayloadType.Json, null)]
                }
            };
            var prediction = Payload("onnx", inference);
            await RejectAsync(direct, plan, prediction, HttpStatusCode.BadRequest);
            await RejectAsync(direct, create, Payload("onnx", inference with { FillBindingsViaApi = true }), HttpStatusCode.Forbidden);
            await RejectAsync(direct, create, Payload("onnx", inference with { ModelUrl = train.ModelUrl }), HttpStatusCode.BadRequest);
            if (storage != null)
            {
                await RejectAsync(direct, create, prediction, HttpStatusCode.BadRequest);
                await UploadAsync(onnx.ModelUrl);
            }
            var mixedOnnx = Payload("onnx", inference);
            mixedOnnx["prompt"] = text.Prompt;
            await RejectAsync(direct, create, mixedOnnx, HttpStatusCode.BadRequest);
            var invalidGuidance = Payload("onnx", inference);
            invalidGuidance["partitioning"] = new JsonObject { ["enabled"] = true, ["guidance"] = 1 };
            await RejectAsync(direct, create, invalidGuidance, HttpStatusCode.BadRequest);
            var personal = Payload("onnx", inference);
            personal["target"] = "Personal";
            await RejectAsync(direct, create, personal, HttpStatusCode.BadRequest);
            prediction["target"] = "Network";
            await RejectAsync(limited, create, prediction, HttpStatusCode.TooManyRequests);
            await CreateAsync(prediction, onnx.TaskId, TaskType.Inference);
            var spec = await PublicGraphSpec(db, onnx.TaskId, _ct);
            using (var execution = JsonDocument.Parse(Present(spec)))
                Require(execution.RootElement.GetProperty("kernelProfile").Deserialize<KernelProfileDto>() ==
                    KernelRuntimeDto.Current.Profile);
            Console.WriteLine("PASS network-only public contracts, unique fields, current default ONNX runtime.");

            var estimate = await QuoteAsync(price);
            train = train with { Training = train.Training with { QuoteId = estimate.QuoteId,
                MaxCostUsd = decimal.Parse(estimate.MaximumUsd, CultureInfo.InvariantCulture) } };
            var mixedTraining = Payload("onnx", train);
            mixedTraining["inference"] = prediction["inference"]!.DeepClone();
            await RejectAsync(direct, create, mixedTraining, HttpStatusCode.BadRequest);
            var oldGraph = new CreateTaskCommand(Requester, train.TaskId, null, train.ModelUrl,
                train.OptimizerModelUrl, train.CheckpointUrl, null, train.Type, false, train.InitialSubtaskId,
                null, train.Training with { QuoteId = null }, null, null);
            await CreateAsync(Payload("onnx", train), train.TaskId, TaskType.Train, JsonSerializer.SerializeToUtf8Bytes(oldGraph));
            await RejectAsync(direct, upload, slot, HttpStatusCode.Forbidden);

            using var preview = await HostRequestAsync(http, plan, direct, generation);
            Require(preview.StatusCode == HttpStatusCode.OK);
            Require(Present(await preview.Content.ReadFromJsonAsync<LanguagePlanDto>(json, _ct)).Revision == text.Revision);
            await CreateAsync(generation, text.TaskId, TaskType.Inference);
            var loraId = Guid.NewGuid();
            var loraPrice = await QuoteAsync(new TrainingQuoteRequest(loraId, "huggingface", 2));
            // Legacy LoRA submissions can have a longer scale than their retries.
            var lora = text with { TaskId = loraId, Type = TaskType.Train, MaxTrainingSteps = 2,
                AdapterRank = 2, QuoteId = loraPrice.QuoteId,
                MaxCostUsd = decimal.Parse(loraPrice.MaximumUsd, CultureInfo.InvariantCulture) * 1.000m };
            await CreateAsync(Payload("huggingface", lora), lora.TaskId, TaskType.Train,
                JsonSerializer.SerializeToUtf8Bytes(lora with { QuoteId = null }, LanguageStore.Json));
            Console.WriteLine("PASS unified task creation, source validation, direct keys only, monthly quota, ONNX and Hugging Face inference, ONNX and LoRA training, replay and key isolation.");

            const string repository = "fixture/vits";
            var revision = new string('a', 40);
            var speech = new PipelineBundle(repository, revision, "text-to-speech", "vits", "mit",
                [new PipelineFile("model.safetensors", "model.safetensors", 1048576, null)])
            {
                Program = new("vits", ["text-to-audio"])
            };
            app.Services.GetRequiredService<PipelineMetadataCache>().Remember(repository, revision, speech);
            var audio = new
            {
                source = "huggingface", type = "Inference",
                definition = new { model = repository, revision, pipeline = "text-to-audio",
                    inputs = new[] { new ModelField("text", "text") },
                    outputs = new[] { new ModelField("audio", "audio", "wav") } },
                run = new { inputs = new { text = "Hello" } }
            };
            await RestrictedAsync(create, audio);
            await RejectAsync(direct, create, audio with { type = "Train" }, HttpStatusCode.BadRequest);
            using var spoken = await HostRequestAsync(http, create, direct, audio);
            Require(spoken.StatusCode == HttpStatusCode.Created, $"Speech task returned {(int)spoken.StatusCode}.");
            var speechTask = Present(await spoken.Content.ReadFromJsonAsync<TaskDto>(json, _ct));
            Require(speechTask.ViaApi && speechTask.Type == TaskType.Inference && speechTask.Id != Guid.Empty &&
                spoken.Headers.Location?.OriginalString == $"/v1/runs/{speechTask.Id}");
            Console.WriteLine("PASS Hugging Face text-to-audio through the same task endpoint.");

            var own = new LanguageStore(db, database.Clock, scope: new RunContext { KeyId = keyId });
            var sibling = new LanguageStore(db, database.Clock, scope: new RunContext { KeyId = otherId });
            foreach (int count in new[] { 1, 8 })
            {
                var previous = Language(count, TaskType.Train);
                previous.BillingKeyId = keyId;
                previous.Status = TaskState.Completed;
                foreach (var stage in previous.Subtasks) stage.Status = SubtaskStatus.Completed;
                db.Tasks.Add(previous);
                await SaveAsync(db);
                reads.Reset();
                Require((await own.CheckpointsAsync(previous.Id, Requester, _ct)).Length == count);
                Require(reads.Statements.Single().Contains("[BillingKeyId]"));
                reads.Reset();
                Require((await sibling.CheckpointsAsync(previous.Id, Requester, _ct)).Length == 0);
                Require(reads.Statements.Single().Contains("[BillingKeyId]"));
            }
            Console.WriteLine("PASS adapter checkpoints scoped to the submitting key, 1 SQL for 1 and 8 stages.");

            async Task UploadAsync(string reference)
            {
                Require(ArtifactReference.TryParse(reference, out var file));
                using var response = await HostRequestAsync(http, upload, direct, file);
                Require(response.StatusCode == HttpStatusCode.OK);
                var ticket = await response.Content.ReadFromJsonAsync<TaskEndpoints.TaskUploadUrlResponse>(json, _ct);
                var uri = new Uri(ticket.UploadUri);
                Require(ticket.BlobUri == reference && uri.IsLoopback && uri.Port == storage!.Port);
                using var put = new HttpRequestMessage(HttpMethod.Put, uri) { Content = new ByteArrayContent([1, 2, 3]) };
                put.Headers.Add("x-ms-blob-type", "BlockBlob");
                using var result = await http.SendAsync(put, _ct);
                Require(result.StatusCode == HttpStatusCode.Created);
            }

            async Task<QuoteDto> QuoteAsync(TrainingQuoteRequest request)
            {
                using var response = await HostRequestAsync(http, quote, direct, request);
                Require(response.StatusCode == HttpStatusCode.OK);
                var result = Present(await response.Content.ReadFromJsonAsync<QuoteDto>(json, _ct));
                Require(result.Unit == "step" && result.Units == request.MaxTrainingSteps && result.QuoteId != null);
                return result;
            }

            async Task CreateAsync(JsonObject payload, Guid id, TaskType type, byte[]? legacyBody = null)
            {
                database.Sql.Reset();
                var path = $"/v1/runs/{id}";
                decimal? maximum = null;
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    using var response = await HostRequestAsync(http, create, direct, payload);
                    Require(response.StatusCode == HttpStatusCode.Created,
                        $"{create} {payload["source"]} {type} attempt {attempt + 1} returned {(int)response.StatusCode}.");
                    Require(response.Headers.Location?.OriginalString == path);
                    var created = Present(await response.Content.ReadFromJsonAsync<TaskDto>(json, _ct));
                    Require(created.Id == id && created.Type == type && created.Status == TaskState.Pending &&
                        created.ViaApi && created.Synthetic && !created.Personal && !created.Mixed);
                    maximum ??= created.EstimatedCost;
                    Require(created.EstimatedCost > 0 && created.EstimatedCost == maximum);
                }
                if (legacyBody != null)
                {
                    var expected = Convert.ToHexString(SHA256.HashData(legacyBody));
                    Require(await PublicSubmissionDigest(db, id, _ct) == expected);
                    var retry = payload.DeepClone().AsObject();
                    var fields = retry["training"]?.AsObject() ?? retry;
                    var amount = Present(fields["maxCostUsd"]).GetValue<decimal>();
                    decimal same = fields == retry
                        ? decimal.Parse(amount.ToString("0.############", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture)
                        : amount * 1.000m;
                    Require(amount == same && same.Scale != amount.Scale);
                    fields["maxCostUsd"] = same;
                    using var response = await HostRequestAsync(http, create, direct, retry);
                    Require(response.StatusCode == HttpStatusCode.Created);
                    var replay = Present(await response.Content.ReadFromJsonAsync<TaskDto>(json, _ct));
                    Require(replay.Id == id && replay.EstimatedCost == maximum);
                    var changed = retry.DeepClone().AsObject();
                    (changed["training"]?.AsObject() ?? changed)["learningRate"] = .002m;
                    await RejectAsync(direct, create, changed, HttpStatusCode.Conflict);
                    fields["maxCostUsd"] = amount + .000001m;
                    await RejectAsync(direct, create, retry, HttpStatusCode.Conflict);
                    Require(await PublicSubmissionDigest(db, id, _ct) == expected);
                }
                Require(database.Sql.Statements.Count(sql => sql.Contains("Pricing.Budget")) == 1);
                await RejectAsync(limited, create, payload, HttpStatusCode.Conflict);
                using var own = await HostRequestAsync(http, path, direct);
                Require(own.StatusCode == HttpStatusCode.OK);
                Require(Present(await own.Content.ReadFromJsonAsync<RunResultsDto>(json, _ct)).Synthetic);
                using var foreign = await HostRequestAsync(http, path, limited);
                Require(foreign.StatusCode == HttpStatusCode.NotFound);
            }
        }
        finally { await app.StopAsync(CancellationToken.None); }

        async Task<IssuedKeyDto> IssueAsync(CreateKey request)
        {
            using var response = await HostRequestAsync(http, "/api/keys", jwt, request);
            Require(response.StatusCode == HttpStatusCode.Created);
            return Present(await response.Content.ReadFromJsonAsync<IssuedKeyDto>(json, _ct));
        }

        async Task RejectAsync<T>(string? key, string route, T payload, HttpStatusCode expected)
        {
            using var response = await HostRequestAsync(http, route, key, payload);
            Require(response.StatusCode == expected, $"{route} expected {(int)expected}, received {(int)response.StatusCode}.");
        }
    }

    private static void CheckMaximumHistory()
    {
        // A zero personal budget and the smallest representable USD differences
        // must survive both reserialization and the migration from older clients.
        static byte[] Body(decimal amount) => JsonSerializer.SerializeToUtf8Bytes(
            new { Prompt = "maxCostUsd", maxCostUsd = amount, epochs = 3 });
        static string Digest(decimal amount) => Convert.ToHexString(SHA256.HashData(Body(amount)));

        Require(MaximumCostIdentity.MatchesOtherScale(Digest(0.000m), Body(0m), "maxCostUsd"u8));
        Require(MaximumCostIdentity.MatchesOtherScale(Digest(1.0000000000000000000000000000m), Body(1m), "maxCostUsd"u8));
        Require(MaximumCostIdentity.MatchesOtherScale(Digest(1m), Body(1.0000000000000000000000000000m), "maxCostUsd"u8));
        Require(!MaximumCostIdentity.MatchesOtherScale(Digest(1m), Body(1.0000000000000000000000000001m), "maxCostUsd"u8));
        Require(!MaximumCostIdentity.MatchesOtherScale(Digest(1m), Body(1.00m), "maxCostUsd"u8, "training"u8));
    }
}
