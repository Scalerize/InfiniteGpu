using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Backend.Features.Templates.Infrastructure;
using InfiniteGPU.Compute.Hub;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    /// <summary>One synthetic public library and one adapter repository. There is no network transport.</summary>
    private sealed class AdapterRepository(string directory) : DelegatingHandler(new RepositoryFixture(
        new(RepositoryFixture.Repository, RepositoryFixture.Revision, Path.Combine(directory, "adapters")),
        new RepositoryFixture.Snapshot(Basis, Commit, Path.Combine(directory, "library"))))
    {
        internal const string Basis = "local/video";
        internal const string Commit = "3af9ddb77eda02834413693b40587967a5e1f764";
        private int _requests;
        internal int Calls => _requests;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref _requests);
            var uri = request.RequestUri!;
            bool primary = uri.AbsolutePath.StartsWith("/api/models/" + RepositoryFixture.Repository + "/", StringComparison.Ordinal);
            if (uri.AbsolutePath.EndsWith("/revision/main", StringComparison.Ordinal))
                request.RequestUri = new UriBuilder(uri) { Path = uri.AbsolutePath[..^4] +
                    (primary ? RepositoryFixture.Revision : Commit) }.Uri;
            var response = await base.SendAsync(request, ct);
            if (primary && response.IsSuccessStatusCode)
            {
                using var original = response.Content;
                var card = (await original.ReadFromJsonAsync<JsonObject>(ct))!;
                card["tags"] = new JsonArray("lora");
                card["cardData"] = new JsonObject { ["base_model"] = Basis };
                response.Content = JsonContent.Create(card);
            }
            return response;
        }
    }

    private static readonly Func<AppDbContext, Guid, IAsyncEnumerable<string>> AdapterUris =
        EF.CompileAsyncQuery((AppDbContext db, Guid id) =>
            db.Subtasks.AsNoTracking().Where(s => s.TaskId == id && s.Pipeline).Select(s => s.OnnxModelBlobUri!));

    internal async Task AdapterCatalogAsync(string directory)
    {
        const string model = RepositoryFixture.Repository;
        const string revision = RepositoryFixture.Revision;
        const string basis = AdapterRepository.Basis;
        const string pin = basis + "@" + AdapterRepository.Commit;
        const string inspect = "/api/models/inspect";
        const string path = "/api/model-runs";
        await SeedAsync();
        await using var db = database.Open();
        await db.Users.ExecuteUpdateAsync(s => s.SetProperty(u => u.SecurityStamp, InitialStamp), _ct);
        using var remote = new AdapterRepository(Path.GetFullPath(directory));
        await using var app = await StartHostAsync(new FakeGateway(), true, replace: services =>
        {
            services.RemoveAll<HubClient>();
            services.AddSingleton(_ => new HubClient(remote));
        });
        using var http = HostClient(app);
        string user = Jwt(app, Requester);
        async Task<JsonElement> Send(string uri, int status, object payload)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = JsonContent.Create(payload) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", user);
            using var response = await http.SendAsync(request, _ct);
            if ((int)response.StatusCode != status)
                throw new InvalidOperationException($"Unexpected HTTP {(int)response.StatusCode} for {uri} (expected {status}).");
            return await response.Content.ReadFromJsonAsync<JsonElement>(_ct);
        }
        try
        {
            var choice = await Send(inspect, 422, new { model });
            Require(choice.GetProperty("alternatives").GetProperty("adapterFiles").GetArrayLength() >= 4);
            var exact = await Send(inspect, 422, new { model = model + "/baked.safetensors", revision });
            var options = exact.GetProperty("alternatives").GetProperty("adapterFiles");
            Require(options.GetArrayLength() == 1 && options[0].GetString() == "baked.safetensors");
            var requested = new PipelineAdapter(basis, "baked.safetensors", "baked", 0.875);
            var result = await Send(inspect, 200, new { model, revision, adapter = requested });
            var signature = result.Deserialize<ModelSignature>(JsonSerializerOptions.Web)!;
            var adapter = requested with { Basis = pin };
            Require(signature.Adapter == adapter && signature.Runtime == PipelineBundle.ComponentRuntime &&
                signature.ComponentPins?[basis] == pin && signature.Pipeline == "text-to-video");
            var pins = signature.ComponentPins!;
            int reads = remote.Calls;
            var repeated = await Send(inspect, 200, new { model, revision, adapter, componentPins = pins });
            Require(repeated.GetProperty("adapter").GetProperty("basis").GetString() == pin && reads == remote.Calls);
            var resumed = await Send(inspect, 200, new { model, revision, adapter = requested, componentPins = pins });
            Require(resumed.GetProperty("adapter").GetProperty("basis").GetString() == pin && reads == remote.Calls);
            foreach (string value in new[] { "", "wrong/model@" + AdapterRepository.Commit, basis + "@main" })
                await Send(inspect, 422, new { model, revision, adapter = requested,
                    componentPins = new Dictionary<string, string> { [basis] = value } });
            Require(reads == remote.Calls);
            var definition = new TemplateDefinition("pipeline", model, signature.Inputs, signature.Outputs, revision,
                signature.Pipeline) { ComponentPins = pins, Adapter = adapter };
            await Send("/api/request-templates", 201, new { name = "Synthetic adapter", definition });
            await Send("/api/request-templates", 422, new { name = "Unpinned", definition = definition with { Adapter = requested } });
            var taskId = Guid.NewGuid();
            var inputs = new { prompt = "Daylight" };
            var quote = await Send(path + "/quote", 200, new { taskId, definition, run = new { inputs } });
            Require(reads == remote.Calls);
            var run = new { inputs, quoteId = quote.GetProperty("quoteId") };
            var other = definition with { Adapter = adapter with { Scale = 0.5 } };
            await Send(path, 409, new { taskId, definition = other, run });
            Require(remote.Calls > reads);
            string expected = ComponentSelection.Uri(model, revision, pins, adapter);
            var cache = app.Services.GetRequiredService<PipelineMetadataCache>();
            Require(cache.TryGet(model, revision, out var cached, ComponentSelection.Key(pins, adapter)) &&
                cached.CacheKey == expected && cached.Adapter == adapter);
            Require(cache.TryGet(model, revision, out var changed, ComponentSelection.Key(pins, other.Adapter)) &&
                changed.Adapter == other.Adapter && changed.CacheKey != expected);
            Require(!cache.TryGet(model, revision, out _, ComponentSelection.Key(pins, adapter with { Scale = 0.125 })));
            // Direct SafeTensors ranges are addressed in place. Only archive
            // formats with an auxiliary directory supply compressed headers.
            Require(cache.CheckpointHeaders(expected) == null);
            reads = remote.Calls;
            await Send(path, 202, new { taskId, definition, run });
            await Send(path, 202, new { taskId, definition, run });
            Require(remote.Calls == reads);
            var rows = await PipelineRows(db, taskId).ToArrayAsync(_ct);
            Require(rows.Length == 1 && (await AdapterUris(db, taskId).ToArrayAsync(_ct)).Single() == expected);
            var job = JsonSerializer.Deserialize<PipelineParameters>(rows[0].Parameters, JsonSerializerOptions.Web)!.Pipeline;
            Require(job.Adapter == adapter && ComponentSelection.Pinned(adapter, job.ComponentPins, job.Limits!.PinnedComponents));
            using var spec = JsonDocument.Parse(rows[0].Spec);
            var persisted = spec.RootElement.GetProperty("pipeline").Deserialize<PipelineJob>(JsonSerializerOptions.Web)!;
            Require(persisted.Adapter == adapter && persisted.Runtime == PipelineBundle.ComponentRuntime);
            Console.WriteLine("PASS adapter discovery, base resolution, metadata cache, pinned template, quote change, SQL assignment and replay.");
        }
        finally { await app.StopAsync(_ct); }
    }
}
