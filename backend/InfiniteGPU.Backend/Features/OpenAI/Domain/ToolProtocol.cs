using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Backend.Features.OpenAI.Domain;

/// <summary>Pinned Qwen chat formats. No model-supplied code, tool address
/// or credentials are interpreted here. Only a settled generation is eligible for extraction.</summary>
internal static partial class ToolProtocol
{
    internal const int Version = 1;
    private const int MaxCatalogBytes = 32 * 1024;
    private const int MaxCatalogSize = 64;
    private const int MaxCalls = 16;
    private const int MaxResultBytes = 32 * 1024;
    private const string Named = "function:";
    private const string Open = "<tool_call>";
    private const string Close = "</tool_call>";
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    private static readonly JsonDocumentOptions Document = new() { AllowDuplicateProperties = false, MaxDepth = 10 };

    // Closed list verified with the pinned weights, not inferred from the family or Hub tag.
    // Exercise new entries with ClusterTests --tool-apps or NativeTests --media-tools.
    internal static bool Supports(string model, string? revision, string? pipeline = "text-generation") =>
        (model, revision, pipeline) switch
        {
            ("Qwen/Qwen2.5-0.5B-Instruct", "7ae557604adf67be50417f59c2c2f167def9a775", "text-generation")
                => true,
            ("Qwen/Qwen3.5-0.8B", "2fc06364715b967f1860aea9cf38778875588b17",
                "text-generation" or "image-text-to-text" or "video-text-to-text") => true,
            _ => false
        };

    internal static int OutputVersion(string model, string? revision, string? pipeline = "text-generation") =>
        Supports(model, revision, pipeline) ? model == "Qwen/Qwen3.5-0.8B" ? XmlVersion : Version :
            throw CompletionError.Invalid("model", "Select a model revision that supports tools.");

    internal static bool CanRead(int version) => version is Version or XmlVersion;

    private static bool Identifier(string? value, int limit) => !string.IsNullOrEmpty(value) &&
        value.Length <= limit && value.AsSpan().IndexOfAnyExcept(
            "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_-".AsSpan()) < 0;

    internal static ToolPolicy? FromRequest(CompletionBody body, bool chat)
    {
        var selection = body.ToolChoice;
        bool hasChoice = selection.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);
        if (!chat && (body.Tools != null || hasChoice || body.ParallelToolCalls.HasValue))
            throw CompletionError.Invalid("tools", "Use tools only with chat completions.");
        if (body.Tools is not { Length: > 0 } tools)
        {
            if (body.ParallelToolCalls.HasValue || hasChoice &&
                (selection.ValueKind != JsonValueKind.String || selection.GetString() != "none"))
                throw CompletionError.Invalid("tools", "Specify the available functions.");
            return null;
        }
        var choice = !hasChoice ? "auto" : selection.ValueKind switch
        {
            JsonValueKind.String when selection.GetString() is "none" or "auto" or "required" => selection.GetString()!,
            JsonValueKind.Object when selection.EnumerateObject().Count() == 2 &&
                selection.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String &&
                type.ValueEquals("function"u8) && selection.TryGetProperty("function", out var function) &&
                function.ValueKind == JsonValueKind.Object && function.EnumerateObject().Count() == 1 &&
                function.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String =>
                    Named + name.GetString(),
            _ => throw CompletionError.Invalid("tool_choice", "Use auto, none, required or a named function.")
        };
        return new ToolPolicy(tools, choice, body.ParallelToolCalls ?? true, Version);
    }

    internal static void Validate(ToolDefinition[] tools, string choice = "auto", bool parallel = true)
    {
        if (tools is not { Length: > 0 and <= MaxCatalogSize })
            throw CompletionError.Invalid("tools", "Provide between 1 and 64 functions.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int bytes = 2;
        foreach (var tool in tools)
        {
            if (tool is not { Type: "function", Function: { } function } ||
                !Identifier(function.Name, 64) || !names.Add(function.Name))
                throw CompletionError.Invalid("tools", "Use unique function names of 1–64 ASCII letters, digits, _ or -.");
            if (function.Strict == true)
                throw CompletionError.Invalid("tools", "Strict generation is unavailable. Omit strict or set it to false.");
            if (function.Parameters.ValueKind != JsonValueKind.Object || function.Description?.Length > 2048 ||
                function.Parameters.GetRawText().Length > MaxCatalogBytes ||
                (bytes += JsonSerializer.SerializeToUtf8Bytes(tool, Wire).Length + 1) > MaxCatalogBytes)
                throw CompletionError.Invalid("tools", "Provide object schemas and at most 32 KiB of function declarations.");
            FunctionSchema.Validate(function.Parameters);
        }
        if (choice is not ("none" or "auto" or "required") &&
            (choice == null || !choice.StartsWith(Named, StringComparison.Ordinal) ||
             !tools.Any(t => t.Function.Name == choice[Named.Length..])))
            throw CompletionError.Invalid("tool_choice", "Choose a declared function.");
    }

    private static bool ValidArguments(ToolDefinition[] tools, string name, JsonElement arguments)
    {
        foreach (var tool in tools)
            if (tool.Function.Name == name)
                return FunctionSchema.Matches(tool.Function.Parameters, arguments);
        return false;
    }

    private static CompletionError InvalidMessages() => CompletionError.Invalid("messages",
        "Alternate user and assistant messages. Supply every tool result once, in call order, before continuing.");

    private static string Content(ChatTurn turn, bool result = false)
    {
        var text = result && turn.Content.ValueKind == JsonValueKind.String ? turn.Content.GetString()! : turn.Text();
        if (text.Contains("<|", StringComparison.Ordinal) || text.Contains("<tool_", StringComparison.Ordinal) ||
            text.Contains("</tool_", StringComparison.Ordinal) || text.Contains("<tools>", StringComparison.Ordinal) ||
            text.Contains("</tools>", StringComparison.Ordinal))
            throw CompletionError.Invalid("messages", "Chat control markers are reserved for the model template.");
        if (result && Encoding.UTF8.GetByteCount(text) > MaxResultBytes)
            throw CompletionError.Invalid("messages", "Provide a tool result excerpt up to 32 KiB.");
        return text;
    }

    internal static string Render(string model, string? revision, ChatTurn[] messages, ToolDefinition[] tools,
        string choice = "auto", bool parallel = true, string? pipeline = "text-generation")
    {
        bool xml = OutputVersion(model, revision, pipeline) == XmlVersion;
        Validate(tools, choice, parallel);
        if (messages is not { Length: > 0 and <= 256 }) throw InvalidMessages();
        var prompt = new StringBuilder();
        int i = 0;
        string? instruction = null;
        if (messages[0] is { Role: "system", ToolCalls: null, ToolCallId: null } system)
        {
            instruction = Content(system);
            i++;
        }
        if (xml) XmlSystem(prompt, instruction, tools, choice, parallel);
        else
        {
            prompt.Append("<|im_start|>system\n").Append(instruction ??
                "You are Qwen, created by Alibaba Cloud. You are a helpful assistant.");
            if (choice != "none")
            {
                prompt.Append("\n\n# Tools\n\nYou may call one or more functions to assist with the user query." +
                    "\n\nYou are provided with function signatures within <tools></tools> XML tags:\n<tools>");
                Declarations(prompt, tools, choice);
                prompt.Append("\n</tools>\n\nFor each function call, return a json object with function name and arguments " +
                    "within <tool_call></tool_call> XML tags:\n<tool_call>\n{\"name\": <function-name>, \"arguments\": <args-json-object>}\n</tool_call>");
                Selection(prompt, choice, parallel);
            }
            prompt.Append("<|im_end|>\n");
        }
        int lastUser = xml ? Array.FindLastIndex(messages, m => m?.Role == "user") : -1;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        bool expectsUser = true;
        while (i < messages.Length)
        {
            var turn = messages[i++];
            if (turn == null || turn.ToolCallId != null || turn.Role != (expectsUser ? "user" : "assistant"))
                throw InvalidMessages();
            prompt.Append("<|im_start|>").Append(turn.Role).Append('\n');
            if (xml && i - 1 == lastUser)
                prompt.Append(pipeline switch
                {
                    "image-text-to-text" => "<|vision_start|><|image_pad|><|vision_end|>",
                    "video-text-to-text" => "<|vision_start|><|video_pad|><|vision_end|>",
                    _ => ""
                });
            if (xml && !expectsUser && i - 1 > lastUser) prompt.Append(NoThinking);
            if (turn.ToolCalls == null)
            {
                var content = Content(turn);
                prompt.Append(xml ? XmlText(content).Trim() : content).Append("<|im_end|>\n");
                expectsUser = !expectsUser;
                continue;
            }

            var calls = turn.ToolCalls;
            if (expectsUser || calls.Length is 0 or > MaxCalls || i + calls.Length > messages.Length)
                throw InvalidMessages();
            if (turn.Content.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) &&
                !(turn.Content.ValueKind == JsonValueKind.String && turn.Content.ValueEquals(""u8)))
                prompt.Append(xml ? XmlText(Content(turn)).Trim() + "\n\n" : Content(turn) + "\n");
            bool first = true;
            foreach (var call in calls)
            {
                if (call is not { Type: "function", Function: { Name: { } name, Arguments: { } json } } ||
                    !Identifier(call.Id, 128) || !ids.Add(call.Id) || Encoding.UTF8.GetByteCount(json) > FunctionSchema.ArgumentBytes)
                    throw InvalidMessages();
                try
                {
                    using var document = JsonDocument.Parse(json, Document);
                    if (!ValidArguments(tools, name, document.RootElement)) throw InvalidMessages();
                    if (!first) prompt.Append('\n');
                    first = false;
                    if (xml) XmlCall(prompt, name, document.RootElement);
                    else prompt.Append("<tool_call>\n{\"name\": \"").Append(name).Append("\", \"arguments\": ")
                        .Append(JsonSerializer.Serialize(document.RootElement, Wire)).Append("}\n</tool_call>");
                }
                catch (JsonException) { throw InvalidMessages(); }
            }
            prompt.Append("<|im_end|>\n<|im_start|>user");
            foreach (var call in calls)
            {
                var response = messages[i++];
                if (response is not { Role: "tool", ToolCalls: null } || response.ToolCallId != call.Id)
                    throw InvalidMessages();
                var result = Content(response, result: true);
                prompt.Append("\n<tool_response>\n").Append(xml ? XmlText(result).Trim() : result).Append("\n</tool_response>");
            }
            prompt.Append("<|im_end|>\n");
            // All results together occupy one user slot in the pinned Qwen format.
        }
        if (expectsUser) throw InvalidMessages();
        prompt.Append("<|im_start|>assistant\n");
        if (xml) prompt.Append(NoThinking);
        return prompt.ToString();
    }

    private static void Declarations(StringBuilder prompt, ToolDefinition[] tools, string choice)
    {
        foreach (var tool in tools)
            if (!choice.StartsWith(Named, StringComparison.Ordinal) || choice[Named.Length..] == tool.Function.Name)
                prompt.Append('\n').Append(JsonSerializer.Serialize(tool, Wire));
    }

    private static void Selection(StringBuilder prompt, string choice, bool parallel)
    {
        if (choice == "required") prompt.Append("\nCall a function now.");
        if (choice.StartsWith(Named, StringComparison.Ordinal))
            prompt.Append("\nCall only ").Append(choice.AsSpan(Named.Length)).Append(" exactly once.");
        else if (!parallel) prompt.Append("\nCall at most one function.");
    }
}
