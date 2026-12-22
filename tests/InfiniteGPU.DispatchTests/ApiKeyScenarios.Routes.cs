using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Auth.Infrastructure;
using InfiniteGPU.Backend.Features.Templates.Infrastructure;
using Microsoft.AspNetCore.Builder;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private async Task<string[]> KeyRoutesAsync(WebApplication app, AppDbContext db)
    {
        using var http = HostClient(app);
        var owner = Jwt(app, Provider);
        var outsider = Jwt(app, Other);
        const string keys = "/api/keys";
        var secrets = new List<string> { owner, outsider };

        async Task<JsonElement> SendAsync(string token, string route, int expected, object? body = null)
        {
            using var response = await HostRequestAsync(http, route, token, body);
            if ((int)response.StatusCode != expected)
                throw new InvalidOperationException($"Key operation expected {expected}, received {(int)response.StatusCode}.");
            if (route.StartsWith(keys, StringComparison.Ordinal)) Require(response.Headers.CacheControl?.NoStore == true);
            string payload = await response.Content.ReadAsStringAsync(_ct);
            if (response.StatusCode != HttpStatusCode.Created)
                Require(secrets.All(s => !payload.Contains(s, StringComparison.Ordinal)));
            return payload.Length == 0 ? default : JsonSerializer.Deserialize<JsonElement>(payload);
        }

        async Task<JsonElement> ListAsync(int offset, int count)
        {
            database.Sql.Reset();
            var page = await SendAsync(owner, $"{keys}?offset={offset}", 200);
            var items = page.GetProperty("items");
            Require(items.GetArrayLength() == count);
            string query = database.Sql.Statements.Single(q => q.Contains("ApiKeys.List"));
            Require(query.Contains("[UserId]") && query.Contains("[IsActive]") && query.Contains("ORDER BY") &&
                query.Contains("[CreatedAtUtc] DESC") && query.Contains("FETCH NEXT") && query.Contains("SUM(") &&
                query.Contains("COUNT(") && !query.Contains(".[Key],"));
            return page;
        }

        await SendAsync(owner, keys + "?offset=-1", 400);
        await SendAsync(owner, keys, 400, new { name = " " });
        await SendAsync(owner, keys, 400, new { name = "Past", expiresAtUtc = DateTime.UtcNow.AddMinutes(-1) });
        await SendAsync(owner, keys, 400, new { name = "Zero", monthlyLimitUsd = 0 });
        var expiresAtUtc = DateTime.UtcNow.AddDays(1);
        var issued = await SendAsync(owner, keys, 201, new
        {
            name = "Rotation", templatesOnly = false, synthetic = true, monthlyLimitUsd = 25m, expiresAtUtc
        });
        Guid id = issued.GetProperty("id").GetGuid();
        var secret = Present(issued.GetProperty("secret").GetString());
        secrets.Add(secret);
        var small = await ListAsync(0, 1);
        Require(small.GetProperty("next").ValueKind == JsonValueKind.Null);
        await SendAsync(outsider, $"{keys}/{id}/rotate", 404, new { });
        await SendAsync(outsider, $"{keys}/{id}/revoke", 404, new { });
        await SendAsync(owner, $"{keys}/{id}/revoke?replacement={Guid.NewGuid()}", 404, new { });
        var templateId = Guid.NewGuid();
        var job = new Entity.Task
        {
            Id = templateId, Type = TaskType.Inference, UserId = Provider, FillBindingsViaApi = true, Name = "Rotation test",
            OnnxModelBlobUri = ArtifactReference.Create(templateId, Guid.NewGuid(), TaskUploadFileType.Model, "model", "onnx"),
            InferenceBindings = [new Entity.TaskInferenceBinding { TensorName = "x", PayloadType = InferencePayloadType.Json }],
            OutputBindings = [new Entity.TaskOutputBinding { TensorName = "y", PayloadType = InferencePayloadType.Json }]
        };
        db.RequestTemplates.Add(TemplateStore.ConvertLegacy(job, id));
        await SaveAsync(db);

        async Task<(int Code, JsonElement Body)> MutateAsync(Guid keyId, string operation)
        {
            using var result = await HostRequestAsync(http, $"{keys}/{keyId}/{operation}", owner, new { });
            Require(result.Headers.CacheControl?.NoStore == true);
            var text = await result.Content.ReadAsStringAsync(_ct);
            return ((int)result.StatusCode, text.Length == 0 ? default : JsonSerializer.Deserialize<JsonElement>(text));
        }

        var attempts = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => MutateAsync(id, "rotate")));
        var child = attempts.Single(r => r.Code == 201).Body;
        Require(attempts.Count(r => r.Code == 409) == 4);
        var replacement = child.GetProperty("id").GetGuid();
        var next = Present(child.GetProperty("secret").GetString());
        secrets.Add(next);
        await SendAsync(owner, $"{keys}/{replacement}/rotate", 409, new { });
        string api = $"/v1/templates/{templateId}";
        await SendAsync(secret, api, 200);
        await SendAsync(next, api, 404);
        var active = await ListAsync(0, 2);
        var metadata = active.GetProperty("items").EnumerateArray().Single(k => k.GetProperty("id").GetGuid() == replacement);
        Require(metadata.GetProperty("rotatedFromId").GetGuid() == id && metadata.GetProperty("synthetic").GetBoolean());
        Require(!metadata.GetProperty("templatesOnly").GetBoolean() && metadata.GetProperty("monthlyLimitUsd").GetString() == "25");
        Require(metadata.GetProperty("expiresAtUtc").GetDateTime().Ticks == expiresAtUtc.Ticks);
        var complete = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => MutateAsync(id, $"revoke?replacement={replacement}")));
        Require(complete.Single(r => r.Code == 200).Body.GetProperty("templates").GetInt32() == 1);
        Require(complete.Single(r => r.Code == 404).Body.ValueKind == JsonValueKind.Undefined);
        await SendAsync(secret, api, 401);
        await SendAsync(next, api, 200);
        await SendAsync(owner, $"{keys}/{id}/rotate", 404, new { });
        await SendAsync(owner, $"{keys}/{replacement}/revoke", 200, new { });
        var paused = await SendAsync(owner, $"/api/request-templates/{templateId}", 200);
        Require(paused.GetProperty("template").GetProperty("state").GetString() == "Paused");

        // Explicit revocation targets the selected key only. A successful preceding rotation
        // is independently visible. Revocation winning the account lock prevents later rotation.
        for (int i = 0; i < 4; ++i)
        {
            var current = await SendAsync(owner, keys, 201, new { name = "Racing key" });
            Guid keyId = current.GetProperty("id").GetGuid();
            var original = Present(current.GetProperty("secret").GetString());
            secrets.Add(original);
            var race = await Task.WhenAll(MutateAsync(keyId, "rotate"), MutateAsync(keyId, "revoke"));
            Require(race[0].Code is 201 or 404 && race[1].Code == 200);
            await SendAsync(original, "/v1/key", 401);
            await SendAsync(owner, $"{keys}/{keyId}/rotate", 404, new { });
            if (race[0].Code == 201)
            {
                var replacementId = race[0].Body.GetProperty("id").GetGuid();
                var replacementValue = Present(race[0].Body.GetProperty("secret").GetString());
                secrets.Add(replacementValue);
                await SendAsync(owner, $"{keys}/{replacementId}/revoke", 200, new { });
                await SendAsync(replacementValue, "/v1/key", 401);
            }
        }

        var protector = app.Services.GetRequiredService<ApiKeyProtector>();
        var newRows = Enumerable.Range(0, 51).Select(_ =>
        {
            var raw = RandomNumberGenerator.GetHexString(64);
            secrets.Add(raw);
            return new Entity.ApiKey { UserId = Provider, Prefix = raw[..16], Key = protector.Fingerprint(raw) };
        });
        db.ApiKeys.AddRange(newRows);
        await SaveAsync(db);
        database.Sql.CaptureSelectTag = "ApiKeys.List";
        var large = await ListAsync(0, 50);
        await database.Sql.InspectPlanAsync("API keys", db, _ct);
        Require(large.GetProperty("next").GetInt32() == 50);
        var tail = await SendAsync(owner, $"{keys}?offset=50", 200);
        var firstIds = large.GetProperty("items").EnumerateArray().Select(k => k.GetProperty("id").GetGuid()).ToHashSet();
        Require(tail.GetProperty("items").EnumerateArray().All(k => !firstIds.Contains(k.GetProperty("id").GetGuid())));
        Console.WriteLine("PASS key routes, concurrent rotations and revocations, inherited limits, atomic transfer and one list read for 1 or 50 rows.");
        return secrets.ToArray();
    }
}
