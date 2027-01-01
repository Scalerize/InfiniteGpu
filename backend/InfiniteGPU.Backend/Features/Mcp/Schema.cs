using System.Text.Json;
using System.Text.Json.Nodes;

namespace InfiniteGPU.Mcp;

internal static class Schema
{
    private const string Id = "12345678-0000-4000-8000-000000000001";
    private const string Model = "Qwen/Qwen2.5-0.5B-Instruct";

    private static JsonObject Type(string type) => new() { ["type"] = type };
    private static JsonObject UUID() => new() { ["type"] = "string", ["format"] = "uuid" };
    private static JsonObject ArrayOf(JsonNode item) => new() { ["type"] = "array", ["items"] = item };
    private static JsonObject Shape(JsonObject properties, params string[] required) => new()
    {
        ["type"] = "object", ["properties"] = properties, ["additionalProperties"] = false,
        ["required"] = JsonSerializer.SerializeToNode(required)
    };

    internal static JsonElement Arguments(Operation op)
    {
        var fields = new JsonObject();
        var example = new JsonObject();
        List<string> required = [];
        if (op.Model)
        {
            fields["model"] = Type("string");
            example["model"] = Model;
            required.Add("model");
        }
        if (op.HasId)
        {
            fields["id"] = op.Completion ? Type("string") : UUID();
            example["id"] = op.Completion ? (op.Chat ? "chatcmpl-" : "cmpl-") + Id.Replace("-", "") : Id;
            required.Add("id");
        }
        if (op.Results) fields["offset"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0, ["maximum"] = 100000 };
        if (op.NeedsReplay || op.Input == Input.Task)
        {
            fields["idempotencyKey"] = new JsonObject
            {
                ["type"] = "string", ["minLength"] = 1, ["maxLength"] = 128,
                ["description"] = "Choose a unique key per operation. Keep it unchanged on retry."
            };
            if (op.NeedsReplay)
            {
                required.Add("idempotencyKey");
                example["idempotencyKey"] = Id;
            }
        }
        if (op.Input != Input.None)
        {
            fields["body"] = Body(op.Input, op.Effect == Effect.Run);
            example["body"] = Sample(op.Input, op.Effect == Effect.Run);
            required.Add("body");
        }
        var schema = Shape(fields, [.. required]);
        schema["examples"] = new JsonArray(example);
        return JsonSerializer.SerializeToElement(schema);
    }

    private static JsonObject Functions() => ArrayOf(Shape(new JsonObject
    {
        ["type"] = new JsonObject { ["const"] = "function" },
        ["function"] = Shape(new JsonObject
        {
            ["name"] = Type("string"), ["description"] = Type("string"),
            ["parameters"] = Type("object"), ["strict"] = new JsonObject { ["const"] = false }
        }, "name", "parameters")
    }, "type", "function"));

    private static JsonObject Run(bool billed)
    {
        var shape = Shape(new JsonObject
        {
            ["inputs"] = Type("object"), ["items"] = ArrayOf(Type("object")),
            ["version"] = Type("integer"), ["max_cost_usd"] = Type("number"), ["quoteId"] = Type("string"),
            ["tools"] = Functions(),
            ["toolResponse"] = Shape(new JsonObject
            {
                ["taskId"] = UUID(),
                ["results"] = ArrayOf(Shape(new JsonObject
                {
                    ["tool_call_id"] = Type("string"), ["content"] = Type("string")
                }, "tool_call_id", "content"))
            }, "taskId", "results")
        }, billed ? ["max_cost_usd"] : []);
        shape["description"] = "For a template, use its version and supply your own functions only when allowTools is true. Keep functions and inputs identical across quotes and continuations. Execute approved tools in your client.";
        return shape;
    }

    private static JsonObject Body(Input input, bool billed)
    {
        var fields = new JsonObject();
        List<string> required = [];
        void Add(string type, params string[] names)
        {
            foreach (var name in names) fields[name] = Type(type);
        }
        void Source() => fields["source"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("onnx", "huggingface") };
        void Definition()
        {
            fields["definition"] = new JsonObject
            {
                ["type"] = "object", ["description"] = "Model definition using the inspected input/output signature, revision and generation settings.",
                ["additionalProperties"] = false, ["properties"] = new JsonObject
                {
                    ["source"] = Type("string"), ["model"] = Type("string"), ["revision"] = Type("string"),
                    ["inputs"] = ArrayOf(Type("object")), ["outputs"] = ArrayOf(Type("object")),
                    ["maxNewTokens"] = Type("integer"), ["allowTools"] = Type("boolean"),
                    ["pipeline"] = Type("string"), ["contextTokens"] = Type("integer"), ["workerCount"] = Type("integer"),
                    ["precision"] = Type("string"), ["resources"] = Type("object"), ["partitioning"] = Type("object"),
                    ["maxItems"] = Type("integer"), ["maxCostUsd"] = Type("number"),
                    ["target"] = new JsonObject { ["const"] = "Network" },
                    ["adapter"] = Type("object"), ["componentPins"] = Type("object")
                }
            };
            fields["run"] = Run(billed);
            fields["uploadGroup"] = UUID();
            Add("string", "name");
        }
        switch (input)
        {
            case Input.TemplateUpload:
                Add("string", "field", "extension"); Add("integer", "version");
                required.AddRange(["field", "extension"]);
                break;
            case Input.GroupUpload:
                fields["files"] = ArrayOf(Shape(new JsonObject
                {
                    ["field"] = Type("string"), ["extension"] = Type("string"), ["model"] = Type("boolean")
                }, "field", "extension"));
                required.Add("files");
                break;
            case Input.TaskUpload:
                fields["taskId"] = UUID(); fields["subtaskId"] = UUID();
                Add("string", "inputName", "fileExtension");
                fields["fileType"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("Model", "Input") };
                required.AddRange(["taskId", "subtaskId", "inputName", "fileExtension"]);
                break;
            case Input.Training:
                Source(); fields["taskId"] = UUID(); Add("integer", "maxTrainingSteps");
                required.AddRange(["source", "taskId", "maxTrainingSteps"]);
                break;
            case Input.Inspect:
                Add("string", "model", "revision", "pipeline", "source");
                Add("object", "componentPins", "adapter"); Add("boolean", "studio");
                fields["inputs"] = ArrayOf(Type("object")); fields["outputs"] = ArrayOf(Type("object"));
                required.Add("model");
                break;
            case Input.Direct:
                Definition(); fields["target"] = new JsonObject { ["const"] = "Network" };
                required.AddRange(["definition", "run"]);
                break;
            case Input.Run: return Run(billed);
            case Input.Plan or Input.Task:
                fields["taskId"] = UUID(); Source();
                fields["type"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("Inference", "Train") };
                fields["target"] = new JsonObject { ["const"] = "Network" };
                Add("string", "name", "model", "revision", "precision", "prompt", "quoteId", "datasetUrl", "datasetSha256");
                Add("integer", "workerCount", "maxNewTokens", "contextTokens", "epochs", "maxTrainingSteps",
                    "sequencesPerStep", "datasetBytes", "adapterRank");
                Add("number", "learningRate", "maxCostUsd"); Add("boolean", "jsonLines");
                fields["resumeFromTaskId"] = UUID(); fields["stop"] = ArrayOf(Type("string"));
                required.AddRange(["source", "type"]);
                if (input == Input.Plan) required.AddRange(["model", "prompt"]);
                else
                {
                    Definition();
                    Add("string", "modelUrl", "optimizerModelUrl", "checkpointUrl", "evalModelUrl");
                    fields["initialSubtaskId"] = UUID(); fields["fillBindingsViaApi"] = new JsonObject { ["const"] = false };
                    Add("object", "inference", "training", "resources", "partitioning");
                    fields["training"]!["description"] = "ONNX training inputs, outputs, quoteId, maxCostUsd and maxTrainingSteps.";
                }
                break;
            case Input.Chat or Input.Text:
                Add("string", "model"); Add("integer", "max_tokens", "max_completion_tokens", "worker_count", "n");
                Add("number", "max_cost_usd", "temperature", "top_p"); fields["stop"] = new JsonObject();
                required.AddRange(["model", "max_cost_usd"]);
                if (input == Input.Chat)
                {
                    fields["messages"] = ArrayOf(Type("object")); fields["tools"] = Functions();
                    fields["tool_choice"] = new JsonObject(); Add("boolean", "parallel_tool_calls");
                    required.Add("messages");
                }
                else
                {
                    fields["prompt"] = new JsonObject { ["type"] = new JsonArray("string", "array") };
                    required.Add("prompt");
                }
                break;
            default: throw new InvalidOperationException();
        }
        return Shape(fields, [.. required]);
    }

    private static JsonObject Sample(Input input, bool billed)
    {
        var run = new JsonObject { ["inputs"] = new JsonObject { ["prompt"] = "2 + 2" } };
        if (billed) run["max_cost_usd"] = 0.01m;
        return input switch
        {
            Input.TemplateUpload => new() { ["field"] = "x", ["extension"] = "npy", ["version"] = 1 },
            Input.GroupUpload => new() { ["files"] = new JsonArray(new JsonObject { ["field"] = "x", ["extension"] = "npy" }) },
            Input.TaskUpload => new() { ["taskId"] = Id, ["subtaskId"] = Id, ["inputName"] = "model", ["fileExtension"] = "onnx" },
            Input.Training => new() { ["taskId"] = Id, ["source"] = "huggingface", ["maxTrainingSteps"] = 1 },
            Input.Task => new() { ["taskId"] = Id, ["source"] = "huggingface", ["type"] = "Train", ["model"] = Model,
                ["prompt"] = "Text", ["quoteId"] = "replace-with-quote", ["maxTrainingSteps"] = 1, ["maxCostUsd"] = 0.01m },
            Input.Plan => new() { ["source"] = "huggingface", ["type"] = "Inference", ["model"] = Model, ["prompt"] = "2 + 2" },
            Input.Inspect => new() { ["model"] = Model },
            Input.Run => run,
            Input.Direct => new() { ["definition"] = new JsonObject { ["source"] = "language", ["model"] = Model,
                ["inputs"] = new JsonArray(new JsonObject { ["name"] = "prompt", ["kind"] = "text" }),
                ["outputs"] = new JsonArray(new JsonObject { ["name"] = "text", ["kind"] = "text" }) }, ["run"] = run },
            Input.Chat => new() { ["model"] = Model, ["max_cost_usd"] = 0.01m,
                ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "2 + 2" }) },
            Input.Text => new() { ["model"] = Model, ["max_cost_usd"] = 0.01m, ["prompt"] = "2 + 2" },
            _ => throw new InvalidOperationException()
        };
    }

    internal static JsonElement Reply(Operation op)
    {
        var data = Type("object");
        data["description"] = op.Output;
        string properties = op.Output switch
        {
            "PriceDto" => "version inputPerMillion outputPerMillion cpuPerThousand gpuPerThousand payoutMode",
            "NetworkActivityDto" => "connectedNodes totalProvidedTasks completionCountLastHour measuredAtUtc",
            "Latency" => "milliseconds",
            "KeyDto" => "keyId templatesOnly synthetic",
            "TemplateSignatureDto" => "id name version source inputs outputs maxItems allowTools",
            "ModelSignature" => "source model inputs outputs supportsTools modelBytes distributed",
            "ModelListDto" => "object data",
            "ModelDescriptorDto" => "id object capabilities",
            "QuoteDto" => "quoteId expiresAtUtc maximumUsd currency",
            "RunAcceptedDto" => "taskId status location maximumUsd synthetic replayed",
            "RunResultsDto" => "taskId status terminal items next chargedUsd maximumUsd synthetic toolCalls toolError",
            "TaskTopologyDto" => "taskId status synthetic devices nodes",
            "TaskReceiptDto" => "taskId status synthetic maximumUsd reservedUsd chargedUsd providerUsd feeUsd transfersBilled lines",
            "TaskDto" => "id status estimatedCost synthetic",
            "GroupUploadDto" => "uploadGroup files",
            "TaskUploadUrlResponse" => "blobUri expiresAtUtc transferId",
            "InputUploadDto" => "uploadId transferId expiresUtc maxBytes",
            "LanguagePlanDto" => "model revision stages workersOnline queued totalModelBytes contextTokens",
            "CancelledCompletionDto" => "id status",
            "CancelledRunDto" => "taskId status terminal",
            "PendingCompletionDto | CompletionResponseDto" => "id object model status choices",
            _ => "taskId"
        };
        var shape = new JsonObject();
        foreach (var name in properties.Split(' '))
            shape[name] = name switch
            {
                "choices" or "items" or "stages" or "data" or "files" or "inputs" or "outputs" or "toolCalls" or
                "nodes" or "lines" => ArrayOf(Type("object")),
                "next" => new JsonObject { ["type"] = new JsonArray("integer", "null") },
                "chargedUsd" => new JsonObject { ["type"] = new JsonArray("string", "null") },
                "milliseconds" or "estimatedCost" or "maxBytes" => Type("number"),
                "maxItems" or "connectedNodes" or "totalProvidedTasks" or "completionCountLastHour" or "devices" or
                "modelBytes" or "totalModelBytes" or "workersOnline" or "contextTokens" => Type("integer"),
                "capabilities" => Type("object"),
                "templatesOnly" or "synthetic" or "terminal" or "replayed" or "supportsTools" or "distributed" or
                "transfersBilled" or "queued" or "allowTools" => Type("boolean"),
                "version" when op.Input == Input.None && op.HasId => Type("integer"),
                _ => Type("string")
            };
        data["properties"] = shape;
        return JsonSerializer.SerializeToElement(Shape(new JsonObject
        {
            ["status"] = Type("integer"), ["data"] = data,
            ["retryAfterSeconds"] = Type("integer"), ["taskId"] = UUID(), ["location"] = Type("string")
        }, "status", "data"));
    }
}
