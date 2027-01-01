using System.Text.Json;
using System.Text.Json.Serialization;

namespace InfiniteGPU.Contracts.Models;

// Public descriptions and wire values only. Connections, handlers and credentials stay with the caller.
public sealed record ToolDefinition(string Type, ToolFunction Function);
public sealed record ToolFunction(string Name, JsonElement Parameters,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Description = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Strict = null);
public sealed record ToolCall(string Id, string Type, ToolInvocation Function);
public sealed record ToolInvocation(string Name, string Arguments);
public sealed record ToolResult([property: JsonPropertyName("tool_call_id")] string ToolCallId, string Content);
public sealed record ToolPolicy(ToolDefinition[] Tools, string Choice = "auto", bool Parallel = true, int Version = 1);
public sealed record ToolResponse(Guid TaskId, ToolResult[] Results);
