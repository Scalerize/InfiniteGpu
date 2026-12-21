using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Azure.Storage.Blobs;
using InfiniteGPU.Backend.Features.Artifacts.Infrastructure;
using InfiniteGPU.Backend.Features.Inference.Application;
using InfiniteGPU.Backend.Features.Inference.Endpoints;
using InfiniteGPU.Backend.Features.Inference.Models;
using InfiniteGPU.Backend.Shared.Options;
using InfiniteGPU.DispatchTests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;

namespace InfiniteGPU.ExecutionTests;

internal static class InferenceScenarios
{
    internal static async Task RunAsync(TestDatabase db)
    {
        var owner = "api-local";
        var token = db.Token;
        var key = "test-" + Guid.NewGuid().ToString("N");
        Guid id = Guid.NewGuid();
        await using var data = db.Open();
        data.Users.Add(new Entity.ApplicationUser { Id = owner, UserName = owner, Balance = 20 });
        data.ApiKeys.Add(new Entity.ApiKey { UserId = owner, Key = key, Prefix = key[..16] });
        data.Tasks.Add(new Entity.Task
        {
            Id = id, Type = TaskType.Inference, UserId = owner, FillBindingsViaApi = true, Name = "template",
            OnnxModelBlobUri = ArtifactReference.Create(id, Guid.NewGuid(), TaskUploadFileType.Model, "model", "onnx"),
            InferenceBindings = [new Entity.TaskInferenceBinding { TensorName = "x", PayloadType = InferencePayloadType.Json }],
            OutputBindings = [new Entity.TaskOutputBinding { TensorName = "y", PayloadType = InferencePayloadType.Json }]
        });
        await data.SaveChangesAsync(token);
        data.ChangeTracker.Clear();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing", Args = [] });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Inference:MaxBodyMiB"] = "2", ["Inference:MaxWaiters"] = "4", ["Inference:MaxWaitSeconds"] = "12",
            ["Inference:MaxBinaryFiles"] = "8", ["Inference:MaxQueuedPerTask"] = "4096",
            ["Inference:MaxConcurrentRequests"] = "12"
        });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var services = builder.Services;
        services.AddScoped(_ => db.Open());
        services.AddSingleton<TimeProvider>(db.Clock);
        services.AddSingleton<DispatchWakeup>();
        services.AddSingleton(new BlobServiceClient("UseDevelopmentStorage=true"));
        services.AddSingleton(Options.Create(new AzureStorageOptions()));
        services.AddSingleton<TaskArtifactStorage>();
        services.AddInference(builder.Configuration);
        services.AddAuthorization();
        await using var app = builder.Build();
        app.UseRateLimiter();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapInferenceEndpoints();
        await app.StartAsync(token);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()), Timeout = TimeSpan.FromSeconds(30) };
        string url = $"/api/inference/tasks/{id}";
        static SubmitInferenceRequest Item(int value, string? name = null) => new()
        {
            RequestId = name, Bindings = [new SubmitInferenceBindingRequest { TensorName = "x", Payload = $"[{value}]" }]
        };
        async Task<InferenceResponseDto> Single(string name, int payload)
        {
            using var reply = await client.PostAsJsonAsync(url, Item(payload, name), token);
            Require(reply.IsSuccessStatusCode, $"Unexpected response {reply.StatusCode}.");
            Require(reply.Headers.CacheControl?.NoStore == true);
            return Present(await reply.Content.ReadFromJsonAsync<InferenceResponseDto>(token));
        }
        try
        {
            using var none = await client.PostAsJsonAsync(url, Item(0), token);
            Require(none.StatusCode == HttpStatusCode.Unauthorized);
            client.DefaultRequestHeaders.Add("X-Api-Key", key.ToUpperInvariant());
            using var wrong = await client.PostAsJsonAsync(url, Item(0), token);
            Require(wrong.StatusCode == HttpStatusCode.Unauthorized);
            client.DefaultRequestHeaders.Remove("X-Api-Key");
            client.DefaultRequestHeaders.Add("X-Api-Key", key);
            client.DefaultRequestHeaders.Add("Prefer", "respond-async");
            var run = await Single("fixed", 1);
            Require(run.State == "pending" && run.Id != Guid.Empty);
            var replay = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Single("fixed", 1)));
            Require(replay.All(r => r.Id == run.Id));
            var race = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Single("new", 8)));
            Require(race.Select(r => r.Id).Distinct().Count() == 1);
            using var conflict = await client.PostAsJsonAsync(url, Item(2, "fixed"), token);
            Require(conflict.StatusCode == HttpStatusCode.Conflict);

            foreach (int count in new[] { 1, 1024 })
            {
                var job = new SubmitInferenceBatchRequest
                {
                    RequestId = "batch-" + count, Items = Enumerable.Range(0, count).Select(i => Item(i)).ToList()
                };
                db.Sql.Reset();
                using var posted = await client.PostAsJsonAsync(url + "/batch", job, token);
                Require(posted.IsSuccessStatusCode, $"Batch HTTP {posted.StatusCode}");
                var batch = Present(await posted.Content.ReadFromJsonAsync<InferenceBatchResponseDto>(token));
                Require(batch.Items.Count == count && batch.Items.Select(x => x.Id).Distinct().Count() == count);
                var sql = db.Sql.Statements;
                Console.WriteLine($"PASS API batch {count}, {sql.Length} SQL commands, {sql.Count(s => s.Contains("OPENJSON("))} OPENJSON.");
                Require(sql.Length == 8 && sql.Count(s => s.Contains("INSERT INTO [Subtasks]")) == 1);
                using var duplicate = await client.PostAsJsonAsync(url + "/batch", job, token);
                var original = Present(await duplicate.Content.ReadFromJsonAsync<InferenceBatchResponseDto>(token));
                Require(original.BatchId == batch.BatchId && original.Items.Select(x => x.Id).SequenceEqual(batch.Items.Select(x => x.Id)));
                if (count > 1)
                {
                    job.Items.RemoveAt(count - 1);
                    using var fewer = await client.PostAsJsonAsync(url + "/batch", job, token);
                    Require(fewer.StatusCode == HttpStatusCode.Conflict);
                }
            }

            client.DefaultRequestHeaders.Remove("Prefer");
            db.Sql.Reset();
            var waiting = Single("fixed", 1);
            for (int n = 0; n < 200 && db.Sql.Statements.Length < 7; n++) await Task.Delay(20, token);
            Require(!waiting.IsCompleted);
            const string response = """{"outputs":[{"tensorName":"y","payload":"[4]"}]}""";
            int touched = await data.Subtasks.Where(s => s.TaskId == id && s.Id == run.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(s => s.Status, SubtaskStatus.Completed)
                    .SetProperty(s => s.ResultsJson, response), token);
            Require(touched == 1);
            app.Services.GetRequiredService<InferenceSignals>().Terminal(id, run.Id);
            var complete = await waiting.WaitAsync(TimeSpan.FromSeconds(3), token);
            Require(complete.State == "success" && complete.Data?["outputs"]?[0]?["payload"]?.ToString() == "[4]");
            Require((await client.GetFromJsonAsync<InferenceResponseDto>("/api/inference/subtasks/" + run.Id, token))?.State == "success");
            Require((await data.ApiKeys.Where(a => a.UserId == owner && a.IsActive)
                .ExecuteUpdateAsync(x => x.SetProperty(a => a.IsActive, false), token)) == 1);
            using var revoked = await client.GetAsync("/api/inference/subtasks/" + run.Id, token);
            Require(revoked.StatusCode == HttpStatusCode.Unauthorized);
            Console.WriteLine("PASS API isolated Kestrel, keys, races, changed inputs, notifications and revocation.");
        }
        finally { await app.StopAsync(CancellationToken.None); }
    }
}
