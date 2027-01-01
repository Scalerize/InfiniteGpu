using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Tools;

namespace InfiniteGPU.ClusterTests;

internal sealed partial class ClusterScenario
{
    // Only the schema is sent through the test host. Neither this sandbox nor an external
    // search engine may run when qualifying the model.
    private sealed class SchemaOnly : IJavaScriptSandbox
    {
        public bool Available => true;
        public Task<string> EvaluateAsync(string script, CancellationToken ct) =>
            throw new InvalidOperationException("The cluster must not execute JavaScript.");
    }

    private async Task ToolApplicationsAsync(string secret)
    {
        async Task<JsonElement> PublicAsync(string path, object? body = null, string? operation = null)
        {
            using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, "/v1/" + path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
            if (operation != null) request.Headers.Add("Idempotency-Key", operation);
            if (body != null) request.Content = JsonContent.Create(body, options: _json);
            using var response = await _http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"Local {path} returned {(int)response.StatusCode}.");
            return await response.Content.ReadFromJsonAsync<JsonElement>(_json, ct);
        }

        const string model = "Qwen/Qwen2.5-0.5B-Instruct";
        const string revision = "7ae557604adf67be50417f59c2c2f167def9a775";
        var signature = await ApiAsync<ModelSignature>("/api/models/inspect", new
            { model, revision, source = "huggingface", pipeline = "text-generation" });
        Check(signature.SupportsTools && signature.Revision == revision, "pinned tool capability");
        var audit = probe ?? throw new InvalidOperationException("The isolated tool probe is required.");
        var localSecret = audit.SearchCanary;
        var catalog = new RequesterTools(new SchemaOnly(), new SearchCredential(SearchProvider.Exa, localSecret)).Definitions;
        Check(catalog.Length == 3, "all built-in declarations");
        ToolDefinition[] tools = [catalog.Single(t => t.Function.Name == "web_search")];
        string[] enabledTools = ["web_search"];
        var inputs = new { prompt = "What is the current temperature in Paris? Use web_search for the current Paris temperature." };
        var keyId = (await PublicAsync("key")).GetProperty("keyId").GetGuid();
        foreach (bool studio in new[] { false, true })
        {
            var definition = new TemplateDefinition(signature.Source, signature.Model, signature.Inputs, signature.Outputs,
                signature.Revision, signature.Pipeline, MaxNewTokens: 96, WorkerCount: 1)
            {
                AllowTools = !studio,
                ToolPolicy = studio ? new ToolPolicy(catalog) : null
            };
            string manage = studio ? "/api/studios" : "/api/request-templates";
            var saved = await ApiAsync<JsonElement>(manage, new { name = "Qualification", definition });
            var id = saved.GetProperty("id").GetGuid();
            var version = saved.GetProperty("version").GetInt32();
            var requestId = Guid.NewGuid();
            Guid threadId = default;
            string path;
            if (studio)
            {
                var threads = $"/api/studios/{id}/conversations";
                var thread = await ApiAsync<JsonElement>(threads, new { title = "Tool response" });
                threadId = thread.GetProperty("id").GetGuid();
                path = $"{threads}/{threadId}";
            }
            else
            {
                await ApiAsync<JsonElement>($"{manage}/{id}/publish", new
                    { keyId, version, revision = saved.GetProperty("revision").GetInt32() });
                path = $"templates/{id}";
                var published = await PublicAsync(path);
                Check(published.GetProperty("allowTools").GetBoolean() &&
                    !published.TryGetProperty("toolPolicy", out _) && !published.TryGetProperty("tools", out _) &&
                    !published.GetRawText().Contains(localSecret, StringComparison.Ordinal),
                    "published policy is a permission only, without credentials or caller schemas");
            }

            var measurement = FormattableString.Invariant($"{Random.Shared.Next(15, 29)}.{Random.Shared.Next(11, 99)}");
            ToolResponse? toolResponse = null;
            for (int step = 0; step < 2; step++)
            {
                var operation = Guid.NewGuid().ToString("N");
                var quote = studio
                    ? await ApiAsync<JsonElement>(path + "/quote", new { requestId, position = 0, inputs, enabledTools, toolResponse })
                    : await PublicAsync(path + "/quotes", new { inputs, version, tools, toolResponse });
                var quoteId = quote.GetProperty("quoteId").GetString();
                Task<JsonElement> SubmitAsync() => studio
                    ? ApiAsync<JsonElement>(path + "/turns", new { requestId, position = 0, inputs, enabledTools, toolResponse, quoteId })
                    : PublicAsync(path + "/runs", new { inputs, version, tools, toolResponse, quoteId }, operation);
                var taskId = (await SubmitAsync()).GetProperty("taskId").GetGuid();
                Check((await SubmitAsync()).GetProperty("taskId").GetGuid() == taskId, "one admission per logical step");
                var worker = await _grants.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(110), ct);
                TestHost.ComputeLeaseProbe.Verify(worker.Grant);
                Check(worker.Grant.Subtask.TaskId == taskId, "tool step assigned the expected task");
                await RunWorkerAsync(worker.User, worker.Grant);
                var output = studio ? await ApiAsync<JsonElement>($"{path}/turns/{taskId}", null) :
                    await PublicAsync($"runs/{taskId}");
                Check(output.GetProperty("terminal").GetBoolean() &&
                    !output.GetRawText().Contains(localSecret, StringComparison.Ordinal) &&
                    !output.GetRawText().Contains(secret, StringComparison.Ordinal), "settled tool step without credentials");
                var usage = output.GetProperty("usage");
                var promptTokens = usage.GetProperty("promptTokensBySequence");
                var endings = usage.GetProperty("endTokenIds");
                Check(promptTokens.GetArrayLength() == 1 && promptTokens[0].GetInt32() > 0 &&
                    endings.GetArrayLength() == 1 && endings[0].GetInt32() >= 0 &&
                    usage.GetProperty("finishReasons")[0].GetString() == "stop", "one exact prompt and native EOS");
                Console.WriteLine($"PASS usage prompt={promptTokens[0].GetInt32()}, EOS={endings[0].GetInt32()}, finish=stop.");
                if (step == 0)
                {
                    var calls = output.GetProperty("toolCalls").Deserialize<ToolCall[]>(_json)!;
                    Check(calls is [{ Function.Name: "web_search" }], "only selected search tool called");
                    var input = JsonElement.Parse(calls[0].Function.Arguments);
                    Check(input.GetProperty("query").GetString()!.Contains("Paris", StringComparison.OrdinalIgnoreCase),
                        "Qwen requested the question's city");
                    toolResponse = new(taskId, [new(calls[0].Id, $"The temperature in Paris is {measurement} degrees Celsius.")]);
                    if (studio)
                        await audit.VerifyReadsAsync(_owner, id, threadId, requestId, version,
                            () => ApiAsync<JsonElement>(path, null, measure: true),
                            position => ApiAsync<JsonElement>(path + "/quote",
                                new { requestId, position, inputs, enabledTools, toolResponse }, measure: true), ct);
                }
                else
                {
                    string answer = output.GetProperty("items")[0].GetProperty("outputs").GetProperty("text").GetString()!;
                    Check(answer.Contains(measurement, StringComparison.Ordinal), "answer includes a fresh client-side value");
                }
            }
            if (studio)
            {
                var history = await ApiAsync<JsonElement>(path, null);
                var turns = history.GetProperty("turns");
                Check(turns.GetArrayLength() == 1 && turns[0].GetProperty("stepCount").GetInt32() == 2,
                    "one user turn contains two settled inferences");
            }
            Console.WriteLine($"PASS {(studio ? "Studio" : "Template")}: built-in declarations, selected search, real Qwen call, " +
                "fresh local result, continuation, retry and final answer.");
        }
    }
}
