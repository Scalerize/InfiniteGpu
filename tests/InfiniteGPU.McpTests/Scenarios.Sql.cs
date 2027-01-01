using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Auth.Infrastructure;
using InfiniteGPU.Backend.Shared.Services;
using InfiniteGPU.Contracts.Models;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Entity = InfiniteGPU.Backend.Data.Entities;
using static InfiniteGPU.McpTests.Matrix;

namespace InfiniteGPU.McpTests;

internal static partial class Scenarios
{
    // Match the ONNX fixture used in the public API tests without any remote model or blob downloads.
    private sealed class ModelSize : ITaskResourceEstimator
    {
        public Task<TaskResourceRequirementsDto> EstimateAsync(string ownerId, TaskType type,
            IEnumerable<string?> artifacts, TaskResourceRequirementsDto? requested, CancellationToken ct) =>
            Task.FromResult(new TaskResourceRequirementsDto { RamBytes = 1L << 30, DiskBytes = 1L << 30, WorkloadRamBytes = 1L << 30 });
    }

    internal static async Task SqlAsync(CancellationToken ct)
    {
        const string server = @"(localdb)\MSSQLLocalDB";
        string name = "InfiniteGPU.McpTests." + Guid.NewGuid().ToString("N");
        using var cert = Certificate();
        using var stub = new Fixture();
        await using var api = Backend(stub, cert, new SqlConnectionStringBuilder
        {
            DataSource = server, InitialCatalog = name, IntegratedSecurity = true, TrustServerCertificate = true,
            ConnectTimeout = 60
        }.ConnectionString);
        await using var scope = api.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var connection = db.Database.GetDbConnection();
        Require(connection.DataSource == server && connection.Database == name, "LocalDB required");
        Require(!await db.Database.CanConnectAsync(ct), "Fresh test catalog required");
        Require(await db.Database.EnsureCreatedAsync(ct), "Could not initialize test catalog");
        try
        {
            Guid templateId = Guid.NewGuid();
            var owner = new Entity.ApplicationUser { UserName = "McpFixture", Balance = 0.1m };
            var protector = scope.ServiceProvider.GetRequiredService<ApiKeyProtector>();
            var key = new Entity.ApiKey
            {
                Id = Fixture.KeyId, Key = protector.Fingerprint(Fixture.Key), Prefix = "test", User = owner,
                Synthetic = true, MonthlyLimitUsd = .02m
            };
            var model = new TemplateDefinition("onnx",
                ArtifactReference.Create(templateId, Guid.NewGuid(), TaskUploadFileType.Model, "model", "onnx"),
                [new ModelField("numbers", "json")], [new ModelField("sum", "json")],
                Resources: new TaskResourceRequirementsDto { RamBytes = 1L << 30, DiskBytes = 1L << 30 });
            db.Users.Add(owner);
            db.ApiKeys.Add(key);
            void Publish(Guid id, string name, TemplateDefinition definition) => db.RequestTemplates.Add(new Entity.RequestTemplate
            {
                Id = id, ApiKeyId = key.Id, UserId = owner.Id, Name = name, Revision = 1,
                State = Entity.TemplateState.Published, PublishedVersion = 1, UpdatedAtUtc = DateTime.UtcNow,
                Versions = [new Entity.TemplateVersion
                {
                    TemplateId = id, Version = 1, CreatedAtUtc = DateTime.UtcNow,
                    DefinitionJson = JsonSerializer.Serialize(definition, JsonSerializerOptions.Web)
                }]
            });
            Publish(templateId, "Synthetic ONNX", model);
            Guid textId = Guid.NewGuid();
            Publish(textId, "Text signature", new TemplateDefinition("language", "Qwen/Qwen2.5-0.5B-Instruct",
                [new ModelField("prompt", "text")], [new ModelField("text", "text")],
                Revision: "7ae557604adf67be50417f59c2c2f167def9a775", Pipeline: "text-generation", MaxNewTokens: 16)
                { AllowTools = true });
            await db.SaveChangesAsync(ct);
            await api.StartAsync(ct);
            stub.LocalOrigin = LocalAddress(api, "http");
            using var back = new HttpMessageInvoker(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false });
            stub.LocalService = back;
            using var http = Client(api, cert);
            using var invalid = Client(api, cert);
            invalid.DefaultRequestHeaders.Authorization = null;
            Task<JsonObject> Send(string message) => SendAsync(http, message, ct);
            var session = scope.ServiceProvider.GetRequiredService<JwtService>().GenerateJwtToken(
                owner.Id, owner.UserName, owner.Email, owner.SecurityStamp);
            await RejectAsync(invalid, ct, session, Initialize());
            await RejectAsync(invalid, ct, Fixture.OtherKey, Initialize());
            await RejectAsync(invalid, ct, Fixture.Key, Initialize(), configure: headers => headers.Add("X-Api-Key", Fixture.Key));
            await RejectAsync(invalid, ct, null, Initialize(), configure: headers => headers.Add("X-Api-Key", Fixture.Key));
            await RejectAsync(invalid, ct, Fixture.Key, Initialize(), configure: headers =>
                headers.TryAddWithoutValidation("Authorization", "Bearer " + Fixture.OtherKey));
            key.ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync(ct);
            await RejectAsync(invalid, ct, Fixture.Key, Initialize());
            key.ExpiresAtUtc = null;
            owner.IsActive = false;
            await db.SaveChangesAsync(ct);
            await RejectAsync(invalid, ct, Fixture.Key, Initialize());
            owner.IsActive = true;
            await db.SaveChangesAsync(ct);
            _ = Result(await Send(Initialize()));
            await DiscoverAsync(Send, 28);
            using var direct = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
                { BaseAddress = stub.LocalOrigin };
            async Task Compare(string tool, string path, JsonNode? args = null)
            {
                var wrapped = Data(await Send(Call(tool, args)));
                using var request = new HttpRequestMessage(HttpMethod.Get, path);
                if (path.StartsWith("/v1/")) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Fixture.Key);
                using var reply = await direct.SendAsync(request, ct);
                var original = await reply.Content.ReadFromJsonAsync<JsonObject>(ct);
                if (tool == "network")
                    Require(wrapped.Remove("measuredAtUtc") && original!.Remove("measuredAtUtc"), "Missing measurement time");
                Require(reply.IsSuccessStatusCode && JsonNode.DeepEquals(wrapped, original),
                    "Wire parity for " + tool);
            }
            await Compare("key", "/v1/key");
            await Compare("models", "/v1/models");
            await Compare("model_get", "/v1/models/Qwen%2FQwen2.5-0.5B-Instruct",
                new JsonObject { ["model"] = "Qwen/Qwen2.5-0.5B-Instruct" });
            await Compare("pricing", "/api/pricing");
            await Compare("network", "/api/tasks/network-stats");
            Require(Data(await Send(Call("latency")))["milliseconds"]!.GetValue<double>() >= 0, "HEAD latency");
            var template = new JsonObject { ["id"] = templateId };
            await Compare("template_get", "/v1/templates/" + templateId, template);
            var textSignature = Data(await Send(Call("template_get", new JsonObject { ["id"] = textId })));
            Require(textSignature["allowTools"]!.GetValue<bool>() && !textSignature.ContainsKey("toolPolicy") &&
                !textSignature.ContainsKey("tools"), "The public signature carries only the tool permission");
            var disabled = template.DeepClone();
            disabled["body"] = JsonNode.Parse("""
                {"inputs":{"numbers":[1,2,3]},"version":1,"tools":[{"type":"function","function":{"name":"double","parameters":{"type":"object"}}}]}
                """);
            Require(Error(await Send(Call("template_quote", disabled))) == 422, "ONNX must never accept caller tools");
            Require(Error(await Send(Call("template_get", new JsonObject { ["id"] = Guid.NewGuid() }))) == 404, "Invalid template");
            key.TemplatesOnly = true;
            await db.SaveChangesAsync(ct);
            await DiscoverAsync(Send, 12);
            Require(Error(await Send(Call("models"))) == 403, "Restricted scope");
            template["body"] = JsonNode.Parse("""{"inputs":{"numbers":[1,2,3]},"version":1,"max_cost_usd":0.01}""");
            var quote = Data(await Send(Call("template_quote", template)));
            template["body"]!["quoteId"] = quote["quoteId"]!.DeepClone();
            template["idempotencyKey"] = "sql-run-1";
            var accepted = Data(await Send(Call("template_run", template)));
            Require(accepted["synthetic"]!.GetValue<bool>(), "Synthetic only");
            var replay = Data(await Send(Call("template_run", template)));
            var id = accepted["taskId"]!.GetValue<string>();
            Require(replay["replayed"]!.GetValue<bool>() && replay["taskId"]!.GetValue<string>() == id, "SQL replay");
            var args = new JsonObject { ["id"] = id };
            await Compare("run_get", "/v1/runs/" + id, args);
            await Compare("run_topology", "/v1/runs/" + id + "/topology", args);
            await Compare("run_receipt", "/v1/runs/" + id + "/receipt", args);
            Require(Data(await Send(Call("run_cancel", args)))["terminal"]!.GetValue<bool>(), "Cancellation");
            var receipt = Data(await Send(Call("run_receipt", args)));
            Require(receipt["reservedUsd"]!.GetValue<string>() == "0" && receipt["chargedUsd"]!.GetValue<string>() == "0",
                "Cancellation must release the hold");
            key.IsActive = false;
            await db.SaveChangesAsync(ct);
            await RejectAsync(invalid, ct, Fixture.Key, Call("key"));
            await RejectAsync(invalid, ct, Fixture.Key, Rpc("tools/list"));
            Require(stub.Logs.Clean, "MCP credential logged");
            Console.WriteLine("PASS T1.6 SQL Server LocalDB, real key authentication, session rejection, expiry, suspension, revocation, templates-only, synthetic ONNX replay, receipt and cancellation.");
        }
        finally
        {
            stub.LocalService = null;
            await api.StopAsync();
            Require(connection.DataSource == server && connection.Database == name, "LocalDB cleanup guard");
            await db.Database.EnsureDeletedAsync();
        }
    }
}
