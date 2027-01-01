using System.Text.Json.Nodes;
using InfiniteGPU.Mcp;
using static InfiniteGPU.McpTests.Matrix;

namespace InfiniteGPU.McpTests;

internal static partial class Scenarios
{
    private static async Task OperationsAsync(Func<string, Task<JsonObject>> send, Dictionary<string, JsonObject> samples, Fixture stub)
    {
        foreach ((string name, JsonObject sample) in samples)
        {
            int before = stub.Requests.Count;
            var reply = await send(Call(name, sample));
            var data = Data(reply);
            int status = Result(reply)["structuredContent"]!["status"]!.GetValue<int>();
            if (name == "key")
            {
                Require(status == 200 && data["synthetic"]!.GetValue<bool>() &&
                    !data["templatesOnly"]!.GetValue<bool>() && data["keyId"]!.GetValue<Guid>() == Fixture.KeyId &&
                    stub.Requests.Count == before, "Key information must come from the current authenticated request");
                continue;
            }
            if (name == "latency") Require(status == 204 && data["milliseconds"]!.GetValue<double>() >= 0, name);
            else
            {
                Require(status == stub.LastStatus, "API status for " + name);
                var original = stub.LastBody!.DeepClone();
                var projected = data.DeepClone();
                // Only these deliberate security projections may differ from the API payload.
                switch (name)
                {
                    case "task_create": original.AsObject().Remove("apiKey"); break;
                    case "template_input": CheckFile(original, projected, "uploadUrl"); break;
                    case "task_upload": CheckFile(original, projected, "uploadUri"); break;
                    case "uploads": CheckFile(original["files"]![0]!, projected["files"]![0]!, "uploadUrl"); break;
                    case "run_get":
                        CheckFile(original["items"]![0]!["outputs"]!["file"]!, projected["items"]![0]!["outputs"]!["file"]!, "url");
                        break;
                }
                Require(JsonNode.DeepEquals(original, projected), "API result for " + name);
            }
            var op = Catalog.ByName["infinitegpu_" + name];
            string path = op.Route.Replace("{id:guid}", Fixture.TaskId).Replace("{id}", op.Chat ? Fixture.Chat : Fixture.Text)
                .Replace("{**model}", "Qwen%2FQwen2.5-0.5B-Instruct");
            Require(stub.Requests.Count == before + 1 && stub.Requests[^1] == (op.Method, path), name + " destination");
            if (op.Effect == Effect.Run) Require(Result(reply)["structuredContent"]!["retryAfterSeconds"]!.GetValue<int>() == 4, name);
            if (data["route"] != null) Require(data["route"]!.GetValue<string>() == path, name + " response");
        }
        var previous = stub.Created;
        Require(Data(await send(Call("run", samples["run"])))["replayed"]!.GetValue<bool>() && stub.Created == previous, "Repeat billing");
        var alias = samples["run"].DeepClone();
        alias["body"]!["definition"]!["source"] = "huggingface";
        alias["body"]!["source"] = "huggingface";
        alias["body"]!["type"] = "Inference";
        var canonical = alias.DeepClone();
        canonical["body"]!.AsObject().Remove("type"); canonical["body"]!.AsObject().Remove("source");
        canonical["idempotencyKey"] = "same-native"; alias["idempotencyKey"] = "same-native";
        _ = Data(await send(Call("task_create", alias)));
        Require(Data(await send(Call("run", canonical)))["replayed"]!.GetValue<bool>() && stub.Created == previous + 1, "Native alias replay");
        canonical["body"]!["run"]!["max_cost_usd"] = 1;
        Require(Error(await send(Call("run", canonical))) == 409, "Replay conflict");
        var noBudget = samples["chat"].DeepClone();
        noBudget["body"]!.AsObject().Remove("max_cost_usd");
        Require(Error(await send(Call("chat", noBudget))) == -32602, "Missing spending approval");
        var legacy = JsonNode.Parse("""{"body":{"source":"onnx","type":"Inference","taskId":"12345678-1000-4000-8000-000000000001","modelUrl":"artifact","inference":{}}}""")!;
        Require(Error(await send(Call("task_create", legacy))) == 403, "Legacy spending not approved");
        legacy["allowKeyBudget"] = true;
        Require(Error(await send(Call("task_create", legacy))) == -32602, "The removed key-budget option was accepted");
        legacy["body"]!["type"] = "Train"; legacy["body"]!["taskId"] = Guid.NewGuid();
        legacy["body"]!["training"] = JsonNode.Parse("""{"maxTrainingSteps":1,"quoteId":"Q1","maxCostUsd":0.1}""");
        legacy.AsObject().Remove("allowKeyBudget");
        _ = Data(await send(Call("task_create", legacy)));
        stub.ConsumeBudget = true;
        Require(Error(await send(Call("chat", samples["chat"]))) == 402, "Key budget");
        stub.ConsumeBudget = false;
        Require(Error(await send(Call("chat", samples["chat"], nested: true))) == 403, "Nested admission");
        var caller = samples["template_run"].DeepClone();
        caller["idempotencyKey"] = "with-tools";
        var input = caller["body"]!.AsObject();
        input["inputs"]!["prompt"] = "private-test-input";
        input["inputs"]!["image"] = Fixture.TaskId;
        input["tools"] = JsonNode.Parse("""
            [{"type":"function","function":{"name":"double","parameters":{"type":"object","properties":{"x":{"type":"integer"}}}}}]
            """);
        input["toolResponse"] = JsonNode.Parse("""
            {"taskId":"12345678-1000-4000-8000-000000000001","results":[{"tool_call_id":"call_1","content":"42"}]}
            """);
        var quote = caller.DeepClone();
        quote.AsObject().Remove("idempotencyKey");
        _ = Data(await send(Call("template_quote", quote)));
        Require(JsonNode.DeepEquals(input, stub.LastSubmission), "Caller tools or multimodal inputs changed before quote");
        _ = Data(await send(Call("template_run", caller)));
        Require(JsonNode.DeepEquals(input, stub.LastSubmission), "Caller tools changed before run");
        Require(Error(await send(Call("template_run", caller, nested: true))) == 403, "Nested tool-enabled admission");
        foreach (var removed in new[] { "enabledTools", "toolPolicy" })
        {
            input[removed] = new JsonArray();
            Require(Error(await send(Call("template_run", caller))) == -32602, "Rejected studio-only field " + removed);
            input.Remove(removed);
        }
        Require(Error(await send(Call("arbitrary_url"))) == -32602, "Unknown operation");
        Require(Error(await send(Call("model_get", new JsonObject { ["model"] = "../keys" }))) == -32602, "Invalid model ID");
        Require(Error(await send(Rpc("tools/list", new JsonObject { ["cursor"] = "bad" }))) == -32602, "Invalid cursor");
        var offset = samples["run_get"].DeepClone();
        offset["offset"] = 32;
        Require(Data(await send(Call("run_get", offset)))["next"] == null, "Result pagination");
        stub.Limited = true;
        var limited = await DiscoverAsync(send, 12);
        Require(limited.Keys.ToHashSet().SetEquals(["pricing", "network", "latency", "key", "template_get", "template_input",
            "template_quote", "template_run", "run_get", "run_topology", "run_receipt", "run_cancel"]), "Assigned key coverage");
        int count = stub.Requests.Count;
        foreach (var name in samples.Keys.Except(limited.Keys))
            Require(Error(await send(Call(name, samples[name]))) == 403, "Direct call bypassed rights " + name);
        Require(stub.Requests.Count == count, "Forbidden operation reached the API");
        stub.Limited = false;
    }

    private static void CheckFile(JsonNode original, JsonNode projected, string link)
    {
        Require(original.AsObject().Remove(link), "Missing API link");
        original.AsObject().Remove("headers");
        Require(projected["method"]!.GetValue<string>() == (link == "url" ? "GET" : "PUT"), "Transfer method");
        foreach (var key in new[] { "method", "transferId", "transferExpiresUtc" })
            Require(projected.AsObject().Remove(key), "Missing transfer metadata");
        if (original["maxBytes"] == null) Require(projected.AsObject().Remove("maxBytes"), "Transfer size");
    }
}
