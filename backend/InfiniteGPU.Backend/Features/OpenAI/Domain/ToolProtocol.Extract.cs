using System.Text;
using System.Text.Json;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Backend.Features.OpenAI.Domain;

internal static partial class ToolProtocol
{
    private static CompletionError InvalidOutput() => new(422, "invalid_tool_output",
        "The model did not produce a complete permitted tool call. No tool was executed.");

    // A generation must consist exclusively of complete calls. Literal snippets or XML examples
    // inside prose never become actions. Neither partial prefixes nor incomplete receipts are parsed.
    internal static ToolCall[]? Extract(Guid taskId, string text, string finishReason, ToolDefinition[] tools,
        string choice = "auto", bool parallel = true, int version = Version)
    {
        if (!CanRead(version)) throw InvalidOutput();
        Validate(tools, choice, parallel);
        var remaining = text.AsSpan().Trim();
        if (!remaining.StartsWith(Open, StringComparison.Ordinal))
        {
            if (choice is not ("none" or "auto") || remaining.StartsWith("<tool_", StringComparison.Ordinal) ||
                version == XmlVersion && (remaining.StartsWith("<function", StringComparison.Ordinal) ||
                    remaining.StartsWith("<parameter", StringComparison.Ordinal) || remaining.StartsWith("<think", StringComparison.Ordinal)) ||
                remaining.StartsWith("</tool_", StringComparison.Ordinal) ||
                remaining.Length > 0 && Open.AsSpan().StartsWith(remaining, StringComparison.Ordinal))
                throw InvalidOutput();
            return null;
        }
        if (finishReason != "stop" || choice == "none") throw InvalidOutput();
        var calls = new List<ToolCall>();
        try
        {
            while (!remaining.IsEmpty)
            {
                if (!remaining.StartsWith(Open, StringComparison.Ordinal) ||
                    calls.Count >= MaxCalls || calls.Count > 0 && (!parallel || choice.StartsWith(Named, StringComparison.Ordinal)))
                    throw InvalidOutput();
                remaining = remaining[Open.Length..].TrimStart();
                int end = remaining.IndexOf(Close, StringComparison.Ordinal);
                if (end <= 0 || end > FunctionSchema.ArgumentBytes + (version == XmlVersion ? 3072 : 256))
                    throw InvalidOutput();
                var block = remaining[..end].TrimEnd();
                var invocation = version == XmlVersion ? XmlInvocation(block, tools) : JsonInvocation(block, tools);
                if (choice.StartsWith(Named, StringComparison.Ordinal) && choice[Named.Length..] != invocation.Name)
                    throw InvalidOutput();
                var id = FormattableString.Invariant($"call_{taskId:N}_{calls.Count}");
                calls.Add(new ToolCall(id, "function", invocation));
                remaining = remaining[(end + Close.Length)..].TrimStart();
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            throw InvalidOutput();
        }
        return calls.ToArray();
    }

    private static ToolInvocation JsonInvocation(ReadOnlySpan<char> json, ToolDefinition[] tools)
    {
        if (json.Contains("<|", StringComparison.Ordinal) || json.Contains("<tool_", StringComparison.Ordinal))
            throw InvalidOutput();
        using var document = JsonDocument.Parse(json.ToString(), Document);
        var value = document.RootElement;
        if (value.ValueKind != JsonValueKind.Object || value.EnumerateObject().Count() != 2 ||
            !value.TryGetProperty("name", out var function) || function.ValueKind != JsonValueKind.String ||
            function.GetString() is not { } name ||
            !value.TryGetProperty("arguments", out var args) || !ValidArguments(tools, name, args))
            throw InvalidOutput();
        var arguments = args.GetRawText();
        if (Encoding.UTF8.GetByteCount(arguments) > FunctionSchema.ArgumentBytes) throw InvalidOutput();
        return new ToolInvocation(name, arguments);
    }
}
