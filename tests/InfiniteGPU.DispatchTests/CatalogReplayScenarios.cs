using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Compute.Hub;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    // One upstream transport per case, including every dependency. A cache miss fails closed without a network request.
    private sealed class ReplayHub : HttpMessageHandler
    {
        internal HttpMessageInvoker? Current { get; set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            (Current ?? throw new InvalidOperationException("No recorded repository selected.")).SendAsync(request, ct);
    }

    private sealed record CatalogCase(string Repository, string Revision, string? Variant, string Outcome, string[] Tasks,
        string? Reason, string? Runtime, long ModelBytes, Dictionary<string, string>? ComponentPins,
        HubSurvey.Choice? Selection, bool NativeDecoder = false, string[]? ComponentTasks = null)
    {
        internal void CheckExecution(string? task, string? source, string? runtime)
        {
            bool language = NativeDecoder && task == "text-generation";
            Require(Tasks.Contains(task));
            Require(source == (language ? "language" : "pipeline"));
            // The common bundle can run on v1 even when an individual operation needs v2.
            var expected = ComponentTasks?.Contains(task) == true ? PipelineBundle.ComponentRuntime : Runtime;
            Require(runtime == (language ? "native" : expected));
        }
    }

    // The form sends the selected component with a blank revision unless the server
    // has already supplied a pin. An adapter basis must always be confirmed with its pin.
    private static IReadOnlyDictionary<string, string> InteractivePins(JsonElement response,
        IReadOnlyDictionary<string, string> selected)
    {
        var menu = response.GetProperty("alternatives").Deserialize<ModelAlternatives>(JsonSerializerOptions.Web)!;
        Require(menu.Components is { Length: > 0 });
        var pins = selected.Keys.ToDictionary(key => key, key => menu.ComponentPins?.GetValueOrDefault(key) ?? "",
            StringComparer.Ordinal);
        foreach (var role in menu.Components!)
        {
            if (role.Role == "adapter_basis")
            {
                string basis = role.Candidates.Single();
                pins[basis] = menu.ComponentPins![basis];
            }
            else Require(role.Optional || role.AllowCompatibleSource || role.Candidates.Any(pins.ContainsKey));
        }
        return pins;
    }

    // Only the two public model-inspection payloads are exported. Credentials, keys,
    // template responses and request headers never enter the WebView fixtures.
    private sealed class SelectorSamples
    {
        private readonly List<string> _lines = [];

        public void Add(string repository, object request, int status, JsonElement response) =>
            _lines.Add(JsonSerializer.Serialize(new { repository, request, status, response }, JsonSerializerOptions.Web));

        public async Task SaveAsync(string directory, JsonElement limits, CancellationToken ct)
        {
            Directory.CreateDirectory(directory);
            await using var entries = Open("webview-inspect.jsonl");
            await using var policy = Open("webview-limits.json");
            foreach (var line in _lines) await entries.WriteLineAsync(line.AsMemory(), ct);
            await policy.WriteLineAsync(limits.GetRawText().AsMemory(), ct);

            StreamWriter Open(string name) =>
                new(new FileStream(Path.Combine(directory, name), FileMode.CreateNew, FileAccess.Write, FileShare.None));
        }
    }

    internal async Task ReplayCatalogAsync(string directory, string? export = null)
    {
        var samples = export == null ? null : new SelectorSamples();
        var recorded = (await File.ReadAllLinesAsync(Path.Combine(directory, "inspect.jsonl"), _ct))
            .Select(line => JsonSerializer.Deserialize<CatalogCase>(line)!).ToDictionary(row => row.Repository);
        string list = Path.Combine(directory, "api-models.txt");
        await File.WriteAllLinesAsync(list, recorded.Keys, _ct);
        string[] options = recorded.Values.Any(item => item.Selection != null)
            ? ["--offline", "--select-gguf", "--choices"] : ["--offline", "--select-gguf"];
        await HubSurvey.RunAsync(list, directory, options, _ct, "api-expected.jsonl");
        await SeedAsync();
        await using var db = database.Open();
        await db.Users.ExecuteUpdateAsync(s => s.SetProperty(u => u.SecurityStamp, InitialStamp), _ct);
        using var router = new ReplayHub();
        await using var app = await StartHostAsync(new FakeGateway(), true, replace: services =>
        {
            services.RemoveAll<HubClient>();
            services.AddSingleton(_ => new HubClient(router));
        });
        using var http = HostClient(app);
        string user = Jwt(app, Requester);
        async Task<JsonElement> Send(string key, string uri, int status, object payload)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = JsonContent.Create(payload) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var response = await http.SendAsync(request, _ct);
            if ((int)response.StatusCode != status)
                throw new InvalidOperationException($"Unexpected HTTP {(int)response.StatusCode} for {uri} (expected {status}).");
            return await response.Content.ReadFromJsonAsync<JsonElement>(_ct);
        }
        try
        {
            var api = await Send(user, "/api/keys", 201, new { name = "Catalog replay", templatesOnly = false, synthetic = true });
            string general = api.GetProperty("secret").GetString()!;
            using var limitsRequest = new HttpRequestMessage(HttpMethod.Get, "/api/task-limits");
            limitsRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", user);
            using var limitsResponse = await http.SendAsync(limitsRequest, _ct);
            limitsResponse.EnsureSuccessStatusCode();
            var limits = await limitsResponse.Content.ReadFromJsonAsync<JsonElement>(_ct);
            Require(limits.GetProperty("pipelines").GetProperty("maxStages").GetInt32() > 0);
            int complete = 0, rejected = 0;
            foreach (var line in await File.ReadAllLinesAsync(Path.Combine(directory, "api-expected.jsonl"), _ct))
            {
                var item = JsonSerializer.Deserialize<CatalogCase>(line)!;
                async Task<JsonElement> Inspect(int status, object payload)
                {
                    var response = await Send(user, "/api/models/inspect", status, payload);
                    samples?.Add(item.Repository, payload, status, response);
                    return response;
                }
                Console.Write($"REPLAY {item.Repository} ");
                using var upstream = new HubSurvey.Audit(Path.Combine(directory, "metadata"), true, item.Repository);
                using var transport = new HttpMessageInvoker(upstream, false);
                router.Current = transport;
                bool success = item.Outcome == "inspected";
                Require(item.Revision == recorded[item.Repository].Revision &&
                    (success || recorded[item.Repository].Outcome != "inspected"));
                string model = item.Variant ?? item.Repository;
                IReadOnlyDictionary<string, string>? componentPins = item.Selection?.Components;
                if (item.Variant != null || item.Selection != null)
                {
                    var choices = await Inspect(422, new { model = item.Repository });
                    if (item.Variant != null)
                        Require(choices.GetProperty("alternatives").GetProperty("variants").EnumerateArray()
                            .Any(x => x.GetString() == item.Variant));
                    if (item.Selection?.Adapter is { } selected)
                        Require(choices.GetProperty("alternatives").GetProperty("adapterFiles").EnumerateArray()
                            .Any(x => x.GetString() == selected.File));
                    if (componentPins is { Count: > 0 })
                    {
                        if (item.Variant != null || samples != null && item.Selection?.Adapter != null)
                            choices = await Inspect(422, new { model, revision = item.Revision, adapter = item.Selection?.Adapter });
                        if (samples != null) componentPins = InteractivePins(choices, componentPins);
                        else if (item.Variant != null)
                            Require(choices.GetProperty("alternatives").GetProperty("components").GetArrayLength() > 0);
                    }
                }
                var start = Stopwatch.GetTimestamp();
                var result = await Inspect(success ? 200 : 422,
                    new { model, revision = item.Variant == null && item.Selection == null ? null : item.Revision,
                        componentPins, adapter = item.Selection?.Adapter });
                long cold = (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (!success)
                {
                    if (item.Reason != null)
                        Require(result.GetProperty("code").GetString() == JsonNamingPolicy.SnakeCaseLower.ConvertName(item.Reason));
                    Require(upstream.Blocker == null);
                    rejected++;
                    Console.WriteLine($"422 {item.Reason} in {cold} ms");
                    continue;
                }

                var signature = result.Deserialize<ModelSignature>(JsonSerializerOptions.Web)!;
                Require(signature.Model == model && signature.Revision == item.Revision && signature.ModelBytes == item.ModelBytes);
                item.CheckExecution(signature.Pipeline, signature.Source, signature.Runtime);
                ComponentSelection.Check(item.ComponentPins, signature.ComponentPins ?? new Dictionary<string, string>(),
                    item.Selection?.Adapter, signature.Adapter);
                if (item.Tasks.Length > 1)
                {
                    Require(signature.Operations != null && item.Tasks.ToHashSet().SetEquals(signature.Operations.Select(x => x.Pipeline)));
                    foreach (var operation in signature.Operations!)
                        item.CheckExecution(operation.Pipeline, operation.Source, operation.Runtime);
                }
                long before = upstream.Bytes;
                int requests = upstream.Requests;
                start = Stopwatch.GetTimestamp();
                foreach (string task in item.Tasks)
                {
                    var selection = new { model, revision = signature.Revision, pipeline = task,
                        componentPins = signature.ComponentPins, adapter = signature.Adapter };
                    var replay = await Send(general, "/v1/models/inspect", 200, selection);
                    Require(replay.GetProperty("pipeline").GetString() == task);
                    item.CheckExecution(task, replay.GetProperty("source").GetString(), replay.GetProperty("runtime").GetString());
                    if (task == "image-to-text")
                    {
                        var field = replay.GetProperty("inputs").EnumerateArray().Single();
                        Require(field.GetProperty("kind").GetString() == "image" && ModelRuns.UsesTokenPricing(task));
                    }
                    if (task == "image-to-video")
                        Require(replay.GetProperty("inputs").EnumerateArray().Any(v => v.GetProperty("kind").GetString() == "image"));
                }
                Require(before == upstream.Bytes && requests == upstream.Requests);
                var elapsed = (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                var policy = limits.GetProperty(signature.Source == "language" ? "language" : "pipelines");
                var definition = new TemplateDefinition(signature.Source, model, signature.Inputs, signature.Outputs,
                    signature.Revision, signature.Pipeline, MaxNewTokens: Math.Min(128, policy.GetProperty("maxNewTokens").GetInt32()))
                    { ComponentPins = signature.ComponentPins, Adapter = signature.Adapter };
                var saved = await Send(user, "/api/request-templates", 201, new { name = item.Repository, definition });
                Require(saved.GetProperty("revision").GetInt32() > 0 && before == upstream.Bytes);
                Console.WriteLine($"200 {signature.Runtime} {string.Join(',', item.Tasks)} cold={cold}ms pinned={elapsed}ms lookups={requests} template=201");
                complete++;
            }
            if (samples != null) await samples.SaveAsync(export!, limits, _ct);
            Console.WriteLine($"PASS selector and public API replay, {complete} inspected, {rejected} actionable diagnostics.");
        }
        finally { await app.StopAsync(_ct); }
    }
}
