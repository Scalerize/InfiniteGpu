using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Client;

/// <summary>Review each proposal, including its endpoint, original server name and exact arguments.</summary>
public sealed record ToolAuthorization(Guid ExchangeId, string Origin, string OriginalName, ToolDefinition Definition, ToolCall Call);
public sealed record ClientOptions(Func<ToolAuthorization, CancellationToken, ValueTask<bool>> Approve,
    ExchangeJournal? Journal = null, TimeSpan? ToolTimeout = null);

public enum ExchangeStage
{
    Preparing, Resuming, Quoting, Inferring, Waiting, Proposed, Approving, Declined, Executing, ResultReady,
    RepeatedAction, ContextReduced, Continuing, Completed, Cancelled, OutcomeUnknown, Failed
}

/// <summary>Progress contains identifiers only, never prompts, arguments, credentials or result bodies.</summary>
public sealed record ExchangeEvent(Guid ExchangeId, ExchangeStage Stage, string? TaskId = null, string? ToolCallId = null);
public sealed record InferenceReply(string? Content, ToolCall[]? ToolCalls, string FinishReason, string? TaskId);

public sealed class UnknownToolOutcomeException(Guid exchangeId, string callId) :
    Exception("The action may have taken effect. Check its status before supplying the confirmed result.")
{
    public Guid ExchangeId { get; } = exchangeId;
    public string ToolCallId { get; } = callId;
}

internal sealed record Message(string Role, string? Content,
    [property: JsonPropertyName("tool_calls")] ToolCall[]? Calls = null,
    [property: JsonPropertyName("tool_call_id")] string? ToolId = null);

// One bounded snapshot per exchange, not a transcript. Tool implementations, endpoints,
// API keys, OAuth tokens, consent decisions and raw model responses never go on disk.
internal sealed class Checkpoint
{
    public int Format { get; init; } = 1;
    public required Guid Id { get; init; }
    public string? Model { get; init; }
    public Guid? TemplateId { get; init; }
    public Dictionary<string, JsonElement>? AdditionalInputs { get; set; }
    public int? TemplateVersion { get; set; }
    public bool AllowTools { get; set; }
    public decimal? Maximum { get; init; }
    public required List<Message> Messages { get; init; }
    public int ContextBytes { get; set; }
    public string? Catalog { get; set; }
    public string? Replay { get; set; }
    public string? Quote { get; set; }
    public Guid? RunId { get; set; }
    public string? ChatId { get; set; }
    public ToolResponse? Previous { get; set; }
    public Message? Pending { get; set; }
    public List<ToolResult> Results { get; init; } = [];
    public string? InFlight { get; set; }
    public string? LastBatch { get; set; }
    public string? Finished { get; set; }
    [JsonIgnore] public string? RemoteId => ChatId ?? RunId?.ToString("D");
}
