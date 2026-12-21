using InfiniteGPU.Compute.Cluster;
using TaskState = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.Backend.Features.OpenAI.Domain;

internal sealed class CompletionError(int status, string code, string message, string? param = null) : Exception(message)
{
    internal int Status { get; } = status;
    internal object Body => new
    {
        error = new
        {
            message = Message, type = Status switch
            {
                401 => "authentication_error", 402 => "insufficient_quota", 409 => "conflict_error",
                429 => "rate_limit_error", >= 500 => "server_error", _ => "invalid_request_error"
            }, param, code
        }
    };
    internal static CompletionError Invalid(string? param, string message) => new(400, "invalid_request", message, param);
    internal static CompletionError Unauthorized() => new(401, "invalid_api_key", "An active InfiniteGPU API key is required.");
    internal static CompletionError Missing() => new(404, "completion_not_found", "The requested completion was not found.");
    internal static CompletionError Conflict() => new(409, "idempotency_conflict",
        "This key already belongs to a different request or a cancellation in progress.", "Idempotency-Key");
    internal static CompletionError Busy() => new(429, "rate_limit_exceeded", "Too many active requests. Retry later.");
    internal static CompletionError Interrupted() => new(503, "stream_interrupted",
        "The generation was interrupted. No replacement text will be appended to this stream.");
}

internal sealed record CompletionTicket(Guid Job, bool Chat, string Model, DateTime CreatedAt, TaskState Status)
{
    internal bool PreviouslyDetached { get; init; }
    internal string Id => (Chat ? "chatcmpl-" : "cmpl-") + Job.ToString("N");
    internal string Location => (Chat ? "/v1/chat/completions/" : "/v1/completions/") + Id;
    internal long Created => new DateTimeOffset(DateTime.SpecifyKind(CreatedAt, DateTimeKind.Utc)).ToUnixTimeSeconds();
    internal bool Terminal => Status is TaskState.Completed or TaskState.Failed;
    internal object Pending => new
    {
        id = Id, @object = "infinitegpu.job", created = Created, model = Model,
        status = Status == TaskState.InProgress ? "running" : "queued"
    };

    internal static Guid ParseId(string id, bool chat)
    {
        string prefix = chat ? "chatcmpl-" : "cmpl-";
        return id.StartsWith(prefix, StringComparison.Ordinal) && Guid.TryParseExact(id.AsSpan(prefix.Length), "N", out var job)
            ? job : throw CompletionError.Missing();
    }
}

internal sealed record CompletionResult(CompletionTicket Ticket, string[] Text, GenerationUsage Tokens)
{
    internal object Usage => new
    {
        prompt_tokens = Tokens.PromptTokens, completion_tokens = Tokens.GeneratedTokens.Sum(),
        total_tokens = checked(Tokens.PromptTokens + Tokens.GeneratedTokens.Sum())
    };

    internal object Response => new
    {
        id = Ticket.Id, @object = Ticket.Chat ? "chat.completion" : "text_completion", created = Ticket.Created,
        model = Ticket.Model, choices = Text.Select(Choice).ToArray(), usage = Usage
    };

    private object Choice(string text, int index)
    {
        var reason = Tokens.FinishReasons[index];
        return Ticket.Chat
            ? new { index, message = new { role = "assistant", content = text }, logprobs = (object?)null, finish_reason = reason }
            : new { index, text, logprobs = (object?)null, finish_reason = reason };
    }
}
