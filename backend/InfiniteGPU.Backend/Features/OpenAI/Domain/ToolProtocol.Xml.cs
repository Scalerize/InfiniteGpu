using System.Buffers;
using System.Text;
using System.Text.Json;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Backend.Features.OpenAI.Domain;

// Fixed Qwen3.5 grammar. No Jinja execution, XML reader, entities or remote schema lookup.
// chat_template.jinja at 2fc06364715b967f1860aea9cf38778875588b17
// SHA-256 273d8e0e683b885071fb17e08d71e5f2a5ddfb5309756181681de4f5a1822d80.
internal static partial class ToolProtocol
{
    private const int XmlVersion = 2;
    private const string NoThinking = "<think>\n\n</think>\n\n";

    private static void XmlSystem(StringBuilder prompt, string? instruction, ToolDefinition[] tools,
        string choice, bool parallel)
    {
        if (choice == "none" && instruction == null) return;
        prompt.Append("<|im_start|>system\n");
        if (choice != "none")
        {
            foreach (var tool in tools)
                if (tool.Function.Parameters.TryGetProperty("properties", out var fields))
                    foreach (var field in fields.EnumerateObject())
                        if (!Identifier(field.Name, 128))
                            throw CompletionError.Invalid("tools", "Use ASCII argument names with letters, digits, _ or -.");
            prompt.Append("# Tools\n\nYou have access to the following functions:\n\n<tools>");
            Declarations(prompt, tools, choice);
            // Require a stricter, calls-only reply so that a quoted demonstration is never dispatched.
            prompt.Append("\n</tools>\n\nTo request a function, reply only with one or more complete calls in this format:\n\n" +
                "<tool_call>\n<function=example_function_name>\n<parameter=example_parameter_1>\nvalue_1\n</parameter>\n" +
                "</function>\n</tool_call>\n\nInclude all required parameters. Write string values directly and other " +
                "values as JSON. For an ordinary answer, respond normally without tool tags.");
            Selection(prompt, choice, parallel);
            if (instruction != null) prompt.Append("\n\n");
        }
        if (instruction != null) prompt.Append(XmlText(instruction).Trim());
        prompt.Append("<|im_end|>\n");
    }

    private static bool Control(string text) => text.Contains("<|", StringComparison.Ordinal) ||
        text.Contains("<tool", StringComparison.Ordinal) || text.Contains("</tool", StringComparison.Ordinal) ||
        text.Contains("<function", StringComparison.Ordinal) || text.Contains("</function", StringComparison.Ordinal) ||
        text.Contains("<parameter", StringComparison.Ordinal) || text.Contains("</parameter", StringComparison.Ordinal) ||
        text.Contains("<think>", StringComparison.Ordinal) || text.Contains("</think>", StringComparison.Ordinal);

    private static string XmlText(string text) => !Control(text) ? text : throw InvalidMessages();

    private static void XmlCall(StringBuilder prompt, string name, JsonElement args)
    {
        prompt.Append("<tool_call>\n<function=").Append(name).Append(">\n");
        foreach (var field in args.EnumerateObject())
        {
            if (!Identifier(field.Name, 128)) throw InvalidMessages();
            prompt.Append("<parameter=").Append(field.Name).Append(">\n");
            prompt.Append(field.Value.ValueKind == JsonValueKind.String
                ? XmlText(field.Value.GetString()!) : JsonSerializer.Serialize(field.Value, Wire));
            prompt.Append("\n</parameter>\n");
        }
        prompt.Append("</function>\n</tool_call>");
    }

    private static string Attribute(ref ReadOnlySpan<char> value, string tag, int limit)
    {
        if (!value.StartsWith(tag, StringComparison.Ordinal)) throw InvalidOutput();
        value = value[tag.Length..];
        int end = value.IndexOf('>');
        if (end < 1 || end > limit) throw InvalidOutput();
        string name = value[..end].ToString();
        if (!Identifier(name, limit)) throw InvalidOutput();
        value = value[(end + 1)..];
        return name;
    }

    private static ToolInvocation XmlInvocation(ReadOnlySpan<char> block, ToolDefinition[] tools)
    {
        const string endFunction = "</function>";
        const string endParameter = "</parameter>";
        string name = Attribute(ref block, "<function=", 64);
        var definition = Array.Find(tools, t => t.Function.Name == name) ?? throw InvalidOutput();
        if (!block.EndsWith(endFunction, StringComparison.Ordinal)) throw InvalidOutput();
        block = block[..^endFunction.Length].Trim();
        var output = new ArrayBufferWriter<byte>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        using var writer = new Utf8JsonWriter(output);
        writer.WriteStartObject();
        while (!block.IsEmpty)
        {
            string key = Attribute(ref block, "<parameter=", 128);
            if (!seen.Add(key) || !definition.Function.Parameters.TryGetProperty("properties", out var fields) ||
                !fields.TryGetProperty(key, out var field)) throw InvalidOutput();
            int end = block.IndexOf(endParameter, StringComparison.Ordinal);
            if (end < 0) throw InvalidOutput();
            var value = block[..end];
            block = block[(end + endParameter.Length)..].TrimStart();
            // Remove only the two delimiter newlines. Interior spaces and line breaks belong to the value.
            if (value.StartsWith("\n", StringComparison.Ordinal)) value = value[1..];
            if (value.EndsWith("\n", StringComparison.Ordinal)) value = value[..^1];
            string text = value.ToString();
            if (Control(text)) throw InvalidOutput();
            writer.WritePropertyName(key);
            if (field.GetProperty("type").ValueEquals("string"u8)) writer.WriteStringValue(text);
            else
            {
                using var item = JsonDocument.Parse(text, Document);
                item.RootElement.WriteTo(writer);
            }
            if (writer.BytesPending + writer.BytesCommitted > FunctionSchema.ArgumentBytes) throw InvalidOutput();
        }
        writer.WriteEndObject();
        writer.Flush();
        if (output.WrittenCount > FunctionSchema.ArgumentBytes) throw InvalidOutput();
        using var args = JsonDocument.Parse(output.WrittenMemory, Document);
        if (!FunctionSchema.Matches(definition.Function.Parameters, args.RootElement)) throw InvalidOutput();
        return new ToolInvocation(name, Encoding.UTF8.GetString(output.WrittenSpan));
    }
}
