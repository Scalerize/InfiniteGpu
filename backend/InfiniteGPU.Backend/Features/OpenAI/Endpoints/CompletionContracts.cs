using System.Text.Json.Serialization;
using InfiniteGPU.Backend.Features.OpenAI.Domain;
using InfiniteGPU.Contracts.Models;
using TaskState = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.Backend.Features.OpenAI.Endpoints;

internal sealed record ModelCapabilitiesDto(bool Completions,
    [property: JsonPropertyName("chat_completions")] bool ChatCompletions,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Tools = false,
    [property: JsonPropertyName("parallel_tool_calls"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    bool ParallelToolCalls = false);

internal sealed record ModelDescriptorDto(string Id, string Object, long Created,
    [property: JsonPropertyName("owned_by")] string OwnedBy, ModelCapabilitiesDto Capabilities)
{
    internal static ModelDescriptorDto From(CompletionModel model, bool enabled)
    {
        bool tools = enabled && ToolProtocol.Supports(model.Id, model.Revision);
        return new(model.Id, "model", model.Created, model.Id[..model.Id.IndexOf('/')],
            new(true, model.Format != ChatFormat.None, tools, tools));
    }
}

internal sealed record ModelListDto(string Object, ModelDescriptorDto[] Data);
internal sealed record CancelledCompletionDto(string Id, string Object, string Status);
internal sealed record PendingCompletionDto(string Id, string Object, long Created, string Model, string Status)
{
    internal static PendingCompletionDto From(CompletionTicket ticket) =>
        new(ticket.Id, "infinitegpu.job", ticket.Created, ticket.Model, ticket.Status == TaskState.InProgress ? "running" : "queued");
}

internal sealed record CompletionUsageDto(
    [property: JsonPropertyName("prompt_tokens")] int PromptTokens,
    [property: JsonPropertyName("completion_tokens")] int CompletionTokens,
    [property: JsonPropertyName("total_tokens")] int TotalTokens)
{
    internal static CompletionUsageDto From(CompletionResult result)
    {
        var generated = result.Tokens.GeneratedTokens.Sum();
        var prompt = result.Tokens.PromptTokens;
        return new(prompt, generated, checked(prompt + generated));
    }
}

internal sealed record AssistantMessageDto(string Role,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Content,
    [property: JsonPropertyName("tool_calls"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    ToolCall[]? ToolCalls = null);
internal sealed record ToolDeltaDto(int Index, string Id, string Type, ToolInvocation Function);
internal sealed record AssistantDeltaDto(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Role,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Content,
    [property: JsonPropertyName("tool_calls"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    ToolDeltaDto[]? ToolCalls = null);

// Greedy decoding has no probability data. The protocol still requires an explicit null.
internal sealed record CompletionLogprobsDto;

internal sealed class CompletionChoiceDto
{
    private CompletionChoiceDto(int index, string? reason) => (Index, FinishReason) = (index, reason);
    public int Index { get; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Text { get; private init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AssistantMessageDto? Message { get; private init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AssistantDeltaDto? Delta { get; private init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public CompletionLogprobsDto? Logprobs => null;
    [JsonPropertyName("finish_reason"), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? FinishReason { get; }

    internal static CompletionChoiceDto Plain(int index, string text, string? reason) =>
        new(index, reason) { Text = text };

    internal static CompletionChoiceDto Chat(int index, string text, string reason) =>
        new(index, reason) { Message = new("assistant", text) };

    internal static CompletionChoiceDto Calls(ToolCall[] calls) =>
        new(0, "tool_calls") { Message = new("assistant", null, calls) };

    internal static CompletionChoiceDto Chunk(int index, AssistantDeltaDto delta, string? reason) =>
        new(index, reason) { Delta = delta };
}

internal sealed record CompletionResponseDto(string Id, string Object, long Created, string Model,
    CompletionChoiceDto[] Choices, CompletionUsageDto? Usage)
{
    internal static CompletionResponseDto From(CompletionResult result)
    {
        var ticket = result.Ticket;
        var choices = new CompletionChoiceDto[result.Text.Length];
        for (int i = 0; i < choices.Length; i++)
        {
            var reason = result.Tokens.FinishReasons[i];
            choices[i] = result.Calls != null ? CompletionChoiceDto.Calls(result.Calls) : ticket.Chat
                ? CompletionChoiceDto.Chat(i, result.Text[i], reason)
                : CompletionChoiceDto.Plain(i, result.Text[i], reason);
        }
        return new(ticket.Id, ticket.Chat ? "chat.completion" : "text_completion", ticket.Created, ticket.Model,
            choices, CompletionUsageDto.From(result));
    }
}
