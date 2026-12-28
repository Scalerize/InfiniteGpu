using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Backend.Features.Templates.Infrastructure;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private static readonly Func<AppDbContext, Guid, CancellationToken, Task<bool>> AutomaticTemplate =
        EF.CompileAsyncQuery((AppDbContext context, Guid id, CancellationToken ct) =>
            context.Tasks.Any(t => t.Id == id && !t.RequiresGpu && !t.RequiresNpu &&
                t.RequiredVideoMemoryBytes == 0 && t.Subtasks.Any() && t.Subtasks.All(s =>
                    !s.RequiresGpu && !s.RequiresNpu && s.RequiredVideoMemoryBytes == 0)));

    internal async Task TemplatesAsync(bool liveMetadata)
    {
        await SeedAsync();
        await using var db = database.Open();
        await db.Users.ExecuteUpdateAsync(s => s.SetProperty(u => u.SecurityStamp, InitialStamp), _ct);
        var templateId = Guid.NewGuid();
        var legacy = new Entity.Task
        {
            Id = templateId, Type = TaskType.Inference, UserId = Requester, Name = "Private ONNX",
            OnnxModelBlobUri = ArtifactReference.Create(templateId, Guid.NewGuid(), TaskUploadFileType.Model, "model", "onnx"),
            InferenceBindings = [new Entity.TaskInferenceBinding { TensorName = "samples", PayloadType = InferencePayloadType.Json }],
            OutputBindings = [new Entity.TaskOutputBinding { TensorName = "predictions", PayloadType = InferencePayloadType.Json }],
            FillBindingsViaApi = true, RequiredRamBytes = GiB, RequiredDiskBytes = GiB
        };
        var draft = TemplateStore.ConvertLegacy(legacy, null);
        draft.State = Entity.TemplateState.Draft;
        draft.PublishedVersion = null;
        db.RequestTemplates.Add(draft);
        await SaveAsync(db);
        await using var app = await StartHostAsync(new FakeGateway(), true);
        // This fixture has no blob service. The real cold lookup is exercised in --files.
        app.Services.GetRequiredService<OnnxWorkloadCache>().Remember(Requester, Present(legacy.OnnxModelBlobUri), GiB);
        using var http = HostClient(app);
        string user = Jwt(app, Requester);
        async Task<JsonElement> Send(string key, string uri, int status, object? body = null, string? replay = null)
        {
            using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, uri);
            if (body != null) request.Content = JsonContent.Create(body);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            if (replay != null) request.Headers.Add("Idempotency-Key", replay);
            using var response = await http.SendAsync(request, _ct);
            if ((int)response.StatusCode != status)
                throw new InvalidOperationException($"Unexpected HTTP {(int)response.StatusCode} for {uri} (expected {status}).");
            var json = await response.Content.ReadAsStringAsync(_ct);
            return string.IsNullOrEmpty(json) ? default : JsonSerializer.Deserialize<JsonElement>(json);
        }
        try
        {
            var a = await Send(user, "/api/keys", 201, new { name = "Image tests", synthetic = true, monthlyLimitUsd = .00055m });
            var b = await Send(user, "/api/keys", 201, new { name = "Other" });
            string secret = a.GetProperty("secret").GetString()!;
            string other = b.GetProperty("secret").GetString()!;
            var keyId = a.GetProperty("id").GetGuid();
            var manage = $"/api/request-templates/{templateId}";
            var api = $"/v1/templates/{templateId}";
            var publish = new { keyId, version = 1, revision = 1 };
            var payload = new { version = 1, inputs = new { samples = new[] { 1, 2, 3 } } };
            database.Sql.Reset();
            var denied = await Send(secret, api + "/runs", 404, payload, "fixed");
            Require(database.Sql.Statements.Count(sql => sql.Contains("[RequestTemplates]")) == 1);
            var message = denied.GetProperty("error").GetString();
            Require(message != null && message.Contains("published with this API key"));
            Require((await Send(secret, $"/v1/templates/{Guid.NewGuid()}", 404)).GetProperty("error").GetString() == message);
            await Send(user, manage + "/publish", 200, publish);
            await Send(user, manage + "/publish", 409, publish);
            await Send(user, "/api/request-templates", 200);
            await Send(user, manage, 200);
            Require((await Send(other, api, 404)).GetProperty("error").GetString() == message);
            await Send(secret, api, 200);
            var rights = await Send(secret, "/v1/key", 200);
            Require(rights.GetProperty("templatesOnly").GetBoolean() && rights.GetProperty("synthetic").GetBoolean());
            await Send(secret, "/v1/uploads", 403, new { files = new[] { new { field = "model", model = true, extension = "onnx" } } });
            await Send(secret, "/v1/models/inspect", 403, new { source = "onnx", model = "missing" });
            var direct = await Send(user, "/api/keys", 201, new { name = "Runs", templatesOnly = false, synthetic = true });
            var general = direct.GetProperty("secret").GetString()!;
            var directRights = await Send(general, "/v1/key", 200);
            Require(!directRights.GetProperty("templatesOnly").GetBoolean() && directRights.GetProperty("synthetic").GetBoolean());
            await Send(general, "/v1/models/inspect", 422, new { source = "onnx", model = Guid.NewGuid().ToString("D") });
            await Send(general, "/v1/uploads", 422, new { files = new[] { new { field = "model", model = true, extension = "exe" } } });
            await Send(secret, "/v1/completions", 403, new { prompt = "a" });
            var quote = await Send(secret, api + "/quotes", 200, payload);
            Require(quote.GetProperty("maximumUsd").GetString() == "0.00008375");
            var body = new { payload.inputs, payload.version, quoteId = quote.GetProperty("quoteId").GetString() };
            var replay = await Task.WhenAll(Enumerable.Range(0, 4)
                .Select(_ => Send(secret, api + "/runs", 202, body, "fixed")));
            Require(replay.Select(r => r.GetProperty("taskId").GetGuid()).Distinct().Count() == 1);
            var id = replay[0].GetProperty("taskId").GetGuid();
            var path = $"/v1/runs/{id}";
            Require(id != templateId && replay[0].GetProperty("synthetic").GetBoolean());
            await Send(secret, api + "/runs", 409, new { inputs = new { samples = new[] { 2 } } }, "fixed");
            await Send(secret, api + "/runs", 402, new { payload.inputs, max_cost_usd = .000001m });
            var distinct = await Send(secret, api + "/runs", 202, body);
            Require(distinct.GetProperty("taskId").GetGuid() != id);
            await Send(other, path, 404);
            await Send(other, path + "/cancel", 404, new { });
            await Send(secret, path, 200);
            var graph = await Send(secret, path + "/topology", 200);
            Require(graph.GetProperty("nodes").GetArrayLength() == 1 &&
                graph.GetProperty("nodes")[0].GetProperty("pc").ValueKind == JsonValueKind.Null);
            await Send(secret, path + "/receipt", 200);
            await Send(user, "/api/api-activity", 200);
            await Send(user, "/api/keys", 200);
            await Send(secret, path + "/cancel", 200, new { });
            await Send(secret, path + "/cancel", 200, new { });
            var receipt = await Send(user, $"/api/tasks/{id}/receipt", 200);
            Require(receipt.GetProperty("reservedUsd").GetString() == "0" && receipt.GetProperty("chargedUsd").GetString() == "0");
            var rotated = await Send(user, $"/api/keys/{keyId}/rotate", 201, new { });
            var next = rotated.GetProperty("secret").GetString()!;
            await Send(next, api, 404);
            await Send(user, $"/api/keys/{keyId}/revoke?replacement={rotated.GetProperty("id").GetGuid()}", 200, new { });
            await Send(secret, api, 401);
            await Send(next, api, 200);
            await Send(next, path, 404);
            await Send(user, $"/api/keys/{rotated.GetProperty("id").GetGuid()}/revoke", 200, new { });
            await Send(next, api, 401);
            Require((await Send(user, manage, 200)).GetProperty("template").GetProperty("state").GetString() == "Paused");
            Console.WriteLine("PASS one-time keys, scope, quotes, ONNX template, concurrent replay, receipts, graph, cancellation and rotation.");

            foreach (var target in new[] { RunTarget.Personal, RunTarget.Mixed })
            {
                legacy.Id = Guid.NewGuid();
                var scoped = TemplateStore.ConvertLegacy(legacy, b.GetProperty("id").GetGuid());
                var version = scoped.Versions.Single();
                var definition = TemplateStore.ReadDefinition(version.DefinitionJson, 1, true) with { Target = target };
                version.DefinitionJson = JsonSerializer.Serialize(definition, JsonSerializerOptions.Web);
                db.RequestTemplates.Add(scoped);
                await SaveAsync(db);
                var route = $"/v1/templates/{scoped.Id}";
                var estimate = await Send(other, route + "/quotes", 200, payload);
                var maximum = estimate.GetProperty("maximumUsd").GetString();
                Require(maximum == (target == RunTarget.Personal ? "0" : "0.00008375"));
                var queued = await Send(other, route + "/runs", 202, new { payload.inputs, quoteId = estimate.GetProperty("quoteId") });
                var taskId = queued.GetProperty("taskId").GetGuid();
                var task = await Send(user, $"/api/tasks/{taskId}", 200);
                Require(task.GetProperty(target == RunTarget.Personal ? "personal" : "mixed").GetBoolean());
                await Send(other, $"/v1/runs/{taskId}/cancel", 200, new { });

                var room = TemplateStore.ConvertLegacy(legacy, null);
                room.Id = Guid.NewGuid();
                room.LegacyTaskId = null;
                room.Kind = Entity.TemplateKind.Studio;
                var roomVersion = room.Versions.Single();
                roomVersion.TemplateId = room.Id;
                roomVersion.DefinitionJson = version.DefinitionJson;
                db.RequestTemplates.Add(room);
                await SaveAsync(db);
                var sessions = $"/api/studios/{room.Id}/conversations";
                var started = await Send(user, sessions, 200, new { title = "Configured destination" });
                var session = sessions + "/" + started.GetProperty("id").GetGuid();
                var prompt = new { requestId = Guid.NewGuid(), position = 0, payload.inputs };
                var roomQuote = await Send(user, session + "/quote", 200, prompt);
                Require(roomQuote.GetProperty("maximumUsd").GetString() == maximum);
                var turn = await Send(user, session + "/turns", 200, new
                {
                    prompt.inputs, prompt.position, prompt.requestId, quoteId = roomQuote.GetProperty("quoteId")
                });
                var turnId = turn.GetProperty("taskId").GetGuid();
                var answer = await Send(user, $"/api/tasks/{turnId}", 200);
                Require(answer.GetProperty(target == RunTarget.Personal ? "personal" : "mixed").GetBoolean());
                await Send(user, session + "/turns/" + turnId + "/cancel", 200, new { });
            }
            Console.WriteLine("PASS personal and mixed template and Studio quotes and destinations.");
            // Turning a task into a template must not import its worker-specific VRAM reservation.
            legacy.Id = Guid.NewGuid();
            legacy.RequiredVideoMemoryBytes = 1;
            var video = TemplateStore.ConvertLegacy(legacy, b.GetProperty("id").GetGuid());
            legacy.RequiredVideoMemoryBytes = 0;
            db.RequestTemplates.Add(video);
            await SaveAsync(db);
            var published = $"/v1/templates/{video.Id}";
            var videoQuote = await Send(other, published + "/quotes", 200, payload);
            Require(videoQuote.GetProperty("profile").GetString() == "cpu" &&
                videoQuote.GetProperty("maximumUsd").GetString() == quote.GetProperty("maximumUsd").GetString());
            var videoRun = await Send(other, published + "/runs", 202, new { payload.inputs, quoteId = videoQuote.GetProperty("quoteId") });
            var videoTask = videoRun.GetProperty("taskId").GetGuid();
            database.Sql.Reset();
            database.Sql.CaptureNextSelect = true;
            Require(await AutomaticTemplate(db, videoTask, _ct));
            Require(database.Sql.Statements.Length == 1);
            await database.Sql.InspectPlanAsync("Automatic ONNX template", db, _ct);
            await Send(other, $"/v1/runs/{videoTask}/cancel", 200, new { });
            Console.WriteLine("PASS ONNX template, automatic placement and unchanged quote without inherited VRAM.");
            var studio = TemplateStore.ConvertLegacy(legacy, null);
            studio.Kind = Entity.TemplateKind.Studio;
            studio.LegacyTaskId = null;
            studio.Id = Guid.NewGuid();
            studio.Versions.Single().TemplateId = studio.Id;
            db.RequestTemplates.Add(studio);
            await SaveAsync(db);
            var workspace = $"/api/studios/{studio.Id}";
            await Send(user, "/api/studios", 200);
            await Send(user, workspace, 200);
            await Send(user, $"/api/request-templates/{studio.Id}", 404);
            await Send(other, $"/v1/templates/{studio.Id}", 404);
            await Send(user, "/api/studios", 422, new { name = "Unsupported", definition = new
                { source = "pipeline", model = "example", pipeline = "any-to-any", inputs = Array.Empty<object>(), outputs = Array.Empty<object>() } });
            var thread = await Send(user, workspace + "/conversations", 200, new { title = "Test" });
            var conversation = workspace + "/conversations/" + thread.GetProperty("id").GetGuid();
            var ask = new { requestId = Guid.NewGuid(), position = 0, payload.inputs };
            var price = await Send(user, conversation + "/quote", 200, ask);
            var send = new { ask.inputs, ask.position, ask.requestId, quoteId = price.GetProperty("quoteId") };
            var answers = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Send(user, conversation + "/turns", 200, send)));
            var taskIdStudio = answers.Select(a => a.GetProperty("taskId").GetGuid()).Distinct().Single();
            var history = await Send(user, conversation, 200);
            Require(history.GetProperty("turns").GetArrayLength() == 1);
            Require((await Send(user, $"/api/tasks/{taskIdStudio}", 200)).GetProperty("studioConversationId").GetGuid() ==
                thread.GetProperty("id").GetGuid());
            await Send(user, conversation + "/turns/" + taskIdStudio, 200);
            await Send(user, conversation + "/turns/" + taskIdStudio + "/cancel", 200, new { });
            await Send(user, workspace + "/state", 200, new { action = "pause", revision = 1 });
            await Send(user, conversation + "/quote", 409, new { requestId = Guid.NewGuid(), position = 1, payload.inputs });
            await Send(user, conversation + "/turns", 200, send);
            await Send(user, workspace + "/state", 200, new { action = "resume", revision = 2 });
            await Send(user, workspace + "/state", 200, new { action = "rename", name = "Renamed", revision = 3 });
            var renamed = await Send(user, workspace, 200);
            Require(renamed.GetProperty("version").GetInt32() == 1);
            var administration = new TemplateAdministration(db, TimeProvider.System);
            var source = TemplateStore.ReadDefinition(studio.Versions.Single().DefinitionJson, 1, false);
            var edited = await administration.SaveAsync(Requester, studio.Id,
                new EditTemplate("Renamed", source with { MaxCostUsd = 0.000001m }, Revision: 4) { Kind = Entity.TemplateKind.Studio }, _ct);
            Require(edited.Version == 2);
            await Send(user, conversation + "/quote", 409, new { requestId = Guid.NewGuid(), position = 1, payload.inputs });
            Require((await Send(user, conversation, 200)).GetProperty("version").GetInt32() == 1);
            var fresh = await Send(user, workspace + "/conversations", 200, new { title = "Version 2" });
            var revised = workspace + "/conversations/" + fresh.GetProperty("id").GetGuid();
            var revisedPrice = await Send(user, revised + "/quote", 200, ask);
            await Send(user, revised + "/turns", 402, new { ask.inputs, ask.position, ask.requestId, quoteId = revisedPrice.GetProperty("quoteId") });
            Require((await Send(user, revised, 200)).GetProperty("turns").GetArrayLength() == 0);
            Console.WriteLine("PASS Studio session, API isolation, persisted turns, concurrent replay, cancellation, pause, versions and ceiling.");
            if (!liveMetadata) return;
            foreach (var model in new[] { "Qwen/Qwen2.5-0.5B-Instruct", "HuggingFaceTB/SmolVLM-256M-Instruct",
                         "kakao-enterprise/vits-ljs", "Qwen/Qwen4-35B-A3B", "sentence-transformers/all-MiniLM-L6-v2" })
            {
                var metadata = await Send(user, "/api/models/inspect", 200, new { model });
                var def = new
                {
                    model, source = metadata.GetProperty("source"), revision = metadata.GetProperty("revision"),
                    inputs = metadata.GetProperty("inputs"), outputs = metadata.GetProperty("outputs"), maxItems = 2,
                    pipeline = metadata.GetProperty("pipeline"), maxNewTokens = 16
                };
                var saved = await Send(user, "/api/request-templates", 201, new { name = model, definition = def });
                var hfId = saved.GetProperty("id").GetGuid();
                var route = $"/v1/templates/{hfId}";
                await Send(user, $"/api/request-templates/{hfId}/publish", 200,
                    new { keyId = b.GetProperty("id").GetGuid(), version = 1, revision = 1 });
                await Send(other, route, 200);
                if (model.StartsWith("HuggingFaceTB")) continue;
                object values = model.StartsWith("Qwen") ? new { prompt = "Hello" } :
                    model.StartsWith("kakao") ? new { text = "Hello" } : new { text = "Hello", other = "Hi" };
                var samples = new { items = new[] { values, values } };
                await Send(other, route + "/quotes", 200, samples);
                database.Sql.Reset();
                var queued = await Send(other, route + "/runs", 202, samples, "once");
                Require(database.Sql.Statements.Count(sql => sql.Contains("Pricing.Pending")) == 1);
                var job = queued.GetProperty("taskId").GetGuid();
                await Send(other, $"/v1/runs/{job}/cancel", 200, new { });
                Console.WriteLine($"PASS local HTTP template with public metadata for {model} ({def.source})");
            }
        }
        finally { await app.StopAsync(CancellationToken.None); }
    }
}
