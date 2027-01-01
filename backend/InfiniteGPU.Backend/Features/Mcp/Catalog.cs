using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;

namespace InfiniteGPU.Mcp;

internal enum Permission { Public, Assigned, General }
internal enum Input { None, TemplateUpload, GroupUpload, TaskUpload, Training, Plan, Task, Inspect, Run, Direct, Chat, Text }
internal enum Effect { Read, Estimate, Upload, Run, Cancel }

internal sealed record Operation(string Name, HttpMethod Method, string Route, Permission Permission,
    Effect Effect, Input Input, string Output, string Description)
{
    internal bool Allowed(Principal principal) => Permission != Permission.General || !principal.Info.TemplatesOnly;
    internal bool HasId => Route.Contains("{id", StringComparison.Ordinal);
    internal bool Model => Route.EndsWith("{**model}", StringComparison.Ordinal);
    internal bool Results => Name == "run_get";
    internal bool Chat => Route.Contains("/chat/", StringComparison.Ordinal);
    internal bool Completion => Route.Contains("completions", StringComparison.Ordinal);
    internal bool NeedsReplay => Effect == Effect.Run && Input != Input.Task;

    internal Tool Describe() => new()
    {
        Name = "infinitegpu_" + Name,
        Description = Description,
        InputSchema = Schema.Arguments(this),
        OutputSchema = Schema.Reply(this),
        Annotations = new ToolAnnotations
        {
            ReadOnlyHint = Effect is Effect.Read or Effect.Estimate,
            DestructiveHint = Effect == Effect.Cancel,
            IdempotentHint = Effect is Effect.Read or Effect.Run,
            OpenWorldHint = true
        },
        Meta = new JsonObject
        {
            ["infinitegpu.app/billable"] = Effect == Effect.Run,
            ["infinitegpu.app/contract"] = Output
        }
    };
}

internal static class Catalog
{
    internal static readonly Operation[] All = Build();
    internal static readonly FrozenDictionary<string, Operation> ByName = All.ToFrozenDictionary(
        op => "infinitegpu_" + op.Name, StringComparer.Ordinal);
    internal static readonly FrozenDictionary<Operation, Tool> Tools = All.ToFrozenDictionary(op => op, op => op.Describe());

    private static Operation[] Build()
    {
        const Permission general = Permission.General, limited = Permission.Assigned, everyone = Permission.Public;
        var get = HttpMethod.Get;
        var post = HttpMethod.Post;
        const string template = "/v1/templates/{id:guid}", run = "/v1/runs/{id:guid}";
        List<Operation> operations =
        [
            new("pricing", get, "/api/pricing", everyone, Effect.Read, Input.None, "PriceDto", "Read the public rate card."),
            new("network", get, "/api/tasks/network-stats", everyone, Effect.Read, Input.None, "NetworkActivityDto", "Read network availability and recent activity."),
            new("latency", HttpMethod.Head, "/api/tasks/network-stats", everyone, Effect.Read, Input.None, "Latency", "Measure milliseconds from this MCP process to the API."),
            new("key", get, "/v1/key", limited, Effect.Read, Input.None, "KeyDto", "Check this key's scope and synthetic mode."),
            new("template_get", get, template, limited, Effect.Read, Input.None, "TemplateSignatureDto", "Read an assigned template by UUID. Only attach your own functions if allowTools is true."),
            new("template_input", post, template + "/inputs", limited, Effect.Upload, Input.TemplateUpload, "InputUploadDto", "Reserve a file input. Send bytes separately using the transfer handle."),
            new("template_quote", post, template + "/quotes", limited, Effect.Estimate, Input.Run, "QuoteDto", "Estimate one call to the published template."),
            new("template_run", post, template + "/runs", limited, Effect.Run, Input.Run, "RunAcceptedDto", "Start one billable template run with a maximum USD amount."),
            new("run_get", get, run, limited, Effect.Read, Input.None, "RunResultsDto", "Read status and one results page. Pass next as offset. File results use transfer handles."),
            new("run_topology", get, run + "/topology", limited, Effect.Read, Input.None, "TaskTopologyDto", "Read the execution topology."),
            new("run_receipt", get, run + "/receipt", limited, Effect.Read, Input.None, "TaskReceiptDto", "Get the compute receipt for a run."),
            new("run_cancel", post, run + "/cancel", limited, Effect.Cancel, Input.None, "CancelledRunDto", "Cancel a queued or running task."),
            new("uploads", post, "/v1/uploads", general, Effect.Upload, Input.GroupUpload, "GroupUploadDto", "Reserve ONNX and input uploads. Transfer bytes separately."),
            new("inspect", post, "/v1/models/inspect", general, Effect.Read, Input.Inspect, "ModelSignature", "Inspect a public model or an ONNX upload before quoting."),
            new("quote", post, "/v1/quotes", general, Effect.Estimate, Input.Direct, "QuoteDto", "Estimate direct inference without starting it."),
            new("run", post, "/v1/runs", general, Effect.Run, Input.Direct, "RunAcceptedDto", "Start billable direct inference with run.max_cost_usd."),
            new("training_quote", post, "/v1/tasks/training/quote", general, Effect.Estimate, Input.Training, "QuoteDto", "Estimate training for a task UUID and maximum step count."),
            new("task_upload", post, "/v1/tasks/upload-url", general, Effect.Upload, Input.TaskUpload, "TaskUploadUrlResponse", "Reserve a model or input for a task. Keep blobUri and transfer bytes separately."),
            new("task_plan", post, "/v1/tasks/plan", general, Effect.Estimate, Input.Plan, "LanguagePlanDto", "Preview placement for a Hugging Face language task."),
            new("task_create", post, "/v1/tasks/create", general, Effect.Run, Input.Task, "TaskDto", "Start a billable ONNX or Hugging Face task. For training pass the quote. Native tasks use taskId for replay. Definition-based inference uses idempotencyKey."),
            new("models", get, "/v1/models", general, Effect.Read, Input.None, "ModelListDto", "List text models and capabilities."),
            new("model_get", get, "/v1/models/{**model}", general, Effect.Read, Input.None, "ModelDescriptorDto", "Read one text model by repository ID.")
        ];
        foreach (bool chat in new[] { false, true })
        {
            string path = chat ? "/v1/chat/completions" : "/v1/completions";
            string suffix = chat ? "chat" : "completion";
            operations.Add(new(suffix, post, path, general, Effect.Run, chat ? Input.Chat : Input.Text,
                "PendingCompletionDto | CompletionResponseDto", $"Start one billable {suffix} request. Poll the returned ID. Functions are declarations only."));
            operations.Add(new(suffix + "_get", get, path + "/{id}", general, Effect.Read, Input.None,
                "PendingCompletionDto | CompletionResponseDto", $"Read a pending or completed {suffix} response."));
            operations.Add(new(suffix + "_cancel", post, path + "/{id}/cancel", general, Effect.Cancel, Input.None,
                "CancelledCompletionDto", $"Cancel a queued or running {suffix} request."));
        }
        return [.. operations];
    }
}
