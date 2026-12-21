using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Backend.Features.OpenAI.Domain;

internal sealed record CompletionInput(LanguageTaskRequest Command, string Digest, bool Chat,
    bool Stream, bool IncludeUsage, bool Detached)
{
    internal const string TextPrefix = "API completion · ";
    internal const string ChatPrefix = "API chat · ";
    internal Guid Id => Command.TaskId;

    private static readonly JsonSerializerOptions RecordJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal static CompletionInput Parse(CompletionBody body, string owner, string? key, bool chat,
        bool detached, LanguageOptions limits)
    {
        if (key != null && (key.Length is 0 or > 128 || key.Any(c => c is < '!' or > '~' or ',')))
            throw CompletionError.Invalid("Idempotency-Key", "Use a single visible ASCII key of 1 to 128 characters.");
        if (string.IsNullOrWhiteSpace(body.Model)) throw CompletionError.Invalid("model", "Specify a model.");
        var model = CompletionModel.Find(body.Model);
        if (body.Temperature is not (null or 0))
            throw CompletionError.Invalid("temperature", "Only greedy decoding with temperature 0 is available.");
        if (body.TopP is not (null or 1))
            throw CompletionError.Invalid("top_p", "Nucleus sampling is unavailable. Omit top_p or use 1.");
        if (body.N is not (null or 1))
            throw CompletionError.Invalid("n", "Only one completion per prompt is supported.");
        if (body.WorkerCount < 0 || body.WorkerCount > limits.MaxWorkers)
            throw CompletionError.Invalid("worker_count", $"Use 0 for automatic placement or 1 to {limits.MaxWorkers} workers.");
        if (body.Stream == true && detached)
            throw CompletionError.Invalid("stream", "Streaming and responding asynchronously are mutually exclusive.");
        if (body.StreamOptions != null && body.Stream != true)
            throw CompletionError.Invalid("stream_options", "Stream options require stream=true.");
        if (body.StreamOptions?.IncludeObfuscation == true)
            throw CompletionError.Invalid("stream_options", "Stream obfuscation is unavailable.");
        if (body.MaxTokens.HasValue && body.MaxCompletionTokens.HasValue)
            throw CompletionError.Invalid("max_tokens", "Specify only one token limit.");

        int count = 1;
        string prompt;
        if (chat)
        {
            if (body.Prompt.ValueKind != JsonValueKind.Undefined)
                throw CompletionError.Invalid("prompt", "Use messages for chat completions.");
            prompt = model.Render(body.Messages);
        }
        else
        {
            if (body.Messages != null) throw CompletionError.Invalid("messages", "Use prompt for text completions.");
            var prompts = Strings(body.Prompt, "prompt", limits.MaxInferenceSequences, limits.MaxPromptBytes, false);
            count = prompts.Length;
            prompt = count == 1 ? prompts[0] : string.Join('\n', prompts.Select(p => JsonSerializer.Serialize(p, RecordJson)));
        }
        if (Encoding.UTF8.GetByteCount(prompt) > limits.MaxPromptBytes)
            throw CompletionError.Invalid(chat ? "messages" : "prompt", "The formatted input exceeds the text limit.");
        // A missing user limit means generate to EOS. Share the server's safety budget across
        // this request's sequences. Only the leader knows the exact remaining tokenizer context.
        int maxTokens = body.MaxTokens ?? body.MaxCompletionTokens ?? limits.MaxNewTokens / count;
        if (maxTokens < 1 || (long)maxTokens * count > limits.MaxNewTokens)
            throw CompletionError.Invalid(body.MaxCompletionTokens.HasValue ? "max_completion_tokens" : "max_tokens",
                $"Use a positive token limit with at most {limits.MaxNewTokens} tokens across the batch.");
        var stop = body.Stop.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? null :
            Strings(body.Stop, "stop", 4, 128, true);

        // Key material never reaches job names, diagnostics, or storage. Scope the replay ID to the
        // requester. Streaming and usage presentation do not change the calculation.
        var id = key == null ? Guid.NewGuid() : new Guid(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(new[] { "InfiniteGPU/v1", owner, key })).AsSpan(0, 16));
        var request = new LanguageTaskRequest
        {
            TaskId = id, Name = (chat ? ChatPrefix : TextPrefix) + model.Id, Model = model.Id, Revision = model.Revision,
            Prompt = prompt, MaxNewTokens = maxTokens, JsonLines = count > 1, WorkerCount = body.WorkerCount ?? 0,
            Stop = stop
        };
        var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1, chat, detached, request.Model, request.Prompt, request.JsonLines, request.WorkerCount,
            request.MaxNewTokens, request.Stop
        })));
        return new(request, digest, chat, body.Stream == true, body.StreamOptions?.IncludeUsage == true, detached);
    }

    private static string[] Strings(JsonElement value, string name, int maximum, int length, bool allowSpaces)
    {
        string Read(JsonElement element)
        {
            if (element.ValueKind != JsonValueKind.String || element.GetString() is not { Length: > 0 } text ||
                text.Length > length || !allowSpaces && string.IsNullOrWhiteSpace(text))
                throw CompletionError.Invalid(name, $"Use nonempty text strings up to {length} characters.");
            return text;
        }

        if (value.ValueKind == JsonValueKind.String) return [Read(value)];
        if (value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 0 && value.GetArrayLength() <= maximum)
            return value.EnumerateArray().Select(Read).ToArray();
        throw CompletionError.Invalid(name, $"Provide a text string or an array of 1 to {maximum} text strings.");
    }
}

internal sealed record StreamSettings(bool? IncludeUsage, bool? IncludeObfuscation);

internal sealed record CompletionBody
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        MaxDepth = 12, PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false, RespectNullableAnnotations = true
    };
    public string? Model { get; init; }
    public JsonElement Prompt { get; init; }
    public ChatTurn[]? Messages { get; init; }
    public JsonElement Stop { get; init; }
    public int? MaxTokens { get; init; }
    public int? MaxCompletionTokens { get; init; }
    public int? WorkerCount { get; init; }
    public double? Temperature { get; init; }
    public double? TopP { get; init; }
    public int? N { get; init; }
    public bool? Stream { get; init; }
    public StreamSettings? StreamOptions { get; init; }
}
