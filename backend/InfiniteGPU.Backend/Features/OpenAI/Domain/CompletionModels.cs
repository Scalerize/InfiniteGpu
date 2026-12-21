using System.Collections.Frozen;
using System.Text;
using System.Text.Json;

namespace InfiniteGPU.Backend.Features.OpenAI.Domain;

internal enum ChatFormat { None, SmolLm, Qwen, TinyLlama }

/// <summary>Pin both the model and the corresponding text-only chat format. No remote template code.</summary>
internal sealed record CompletionModel(string Id, string Revision, long Created, ChatFormat Format = ChatFormat.None)
{
    internal static readonly CompletionModel[] All =
    [
        new("HuggingFaceTB/SmolLM2-135M", "93efa2f097d58c2a74874c7e644dbc9b0cee75a2", 1730335564),
        new("Qwen/Qwen2.5-0.5B", "060db6499f32faf8b98477b0a26969ef7d8b9987", 1726402539),
        new("Qwen/Qwen2.5-14B", "97e1e76335b7017d8f67c08a19d103c0504298c9", 1726402698),
        new("HuggingFaceTB/SmolLM2-135M-Instruct", "12fd25f77366fa6b3b4b768ec3050bf629380bac", 1730382070, ChatFormat.SmolLm),
        new("Qwen/Qwen2.5-0.5B-Instruct", "7ae557604adf67be50417f59c2c2f167def9a775", 1726487566, ChatFormat.Qwen),
        new("Qwen/Qwen2.5-14B-Instruct", "cf98f3b3bbb457ad9e2bb7baf9a0125b6b88caa8", 1726487770, ChatFormat.Qwen),
        new("TinyLlama/TinyLlama-1.1B-Chat-v1.0", "fe8a4ea1ffedaf415f4da2f062534de366a451e6", 1703917650, ChatFormat.TinyLlama)
    ];

    private static readonly FrozenDictionary<string, CompletionModel> ById =
        All.ToFrozenDictionary(m => m.Id, StringComparer.Ordinal);

    internal static CompletionModel Find(string? id) =>
        id != null && ById.TryGetValue(id, out var model)
            ? model : throw new CompletionError(404, "model_not_found", "Select an available model from /v1/models.", "model");

    internal object Descriptor => new
    {
        id = Id, @object = "model", created = Created, owned_by = Id[..Id.IndexOf('/')],
        capabilities = new { completions = true, chat_completions = Format != ChatFormat.None }
    };

    internal string Render(ChatTurn[]? messages)
    {
        if (Format == ChatFormat.None)
            throw CompletionError.Invalid("model", "Use an instruction-tuned chat model from /v1/models.");
        if (messages is not { Length: > 0 and <= 256 })
            throw CompletionError.Invalid("messages", "Provide between 1 and 256 text messages.");
        var prompt = new StringBuilder();
        var tiny = Format == ChatFormat.TinyLlama;
        if (!tiny && messages[0]?.Role != "system")
            Append("system", Format == ChatFormat.Qwen ? "You are Qwen, created by Alibaba Cloud. You are a helpful assistant."
                : "You are a helpful AI assistant named SmolLM, trained by Hugging Face");

        bool userNext = true;
        for (int i = 0; i < messages.Length; i++)
        {
            var turn = messages[i];
            if (turn == null || !(i == 0 && turn.Role == "system") && turn.Role != (userNext ? "user" : "assistant"))
                throw CompletionError.Invalid("messages", "Use an optional system message, then alternate user and assistant.");
            var text = turn.Text();
            if (text.Contains("<|", StringComparison.Ordinal) || tiny && (text.Contains("</s>") || text.Contains("<s>")))
                throw CompletionError.Invalid("messages", "Chat control markers are reserved for the model template.");
            Append(turn.Role!, text);
            if (turn.Role != "system") userNext = !userNext;
        }
        if (userNext) throw CompletionError.Invalid("messages", "End the conversation with a user message.");
        return prompt.Append(tiny ? "<|assistant|>" : "<|im_start|>assistant\n").ToString();

        void Append(string role, string content)
        {
            if (tiny) prompt.Append("<|").Append(role).Append("|>\n").Append(content).Append("</s>\n");
            else prompt.Append("<|im_start|>").Append(role).Append('\n').Append(content).Append("<|im_end|>\n");
        }
    }
}

internal sealed record ChatTurn(string? Role, JsonElement Content)
{
    internal string Text()
    {
        var item = Content;
        if (item.ValueKind == JsonValueKind.Array && item.GetArrayLength() == 1)
        {
            var part = item[0];
            if (part.ValueKind == JsonValueKind.Object && part.EnumerateObject().Count() == 2 &&
                part.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String &&
                type.GetString() == "text" && part.TryGetProperty("text", out var value)) item = value;
        }
        if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
            throw CompletionError.Invalid("messages", "Each message needs a nonempty string or one text content part.");
        return item.GetString()!;
    }
}
