using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Tools;

namespace InfiniteGPU.Client;

/// <summary>A catalog of trusted, caller-owned implementations. Changes apply to the next exchange.</summary>
public sealed class ToolKit
{
    internal sealed record Entry(ToolDefinition Definition, string Origin, string OriginalName,
        Func<Guid, ToolCall, CancellationToken, Task<ToolResult>> Handler);
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();
    private int _catalogBytes = 2;

    public IReadOnlyList<ToolDefinition> Definitions => Snapshot().Select(e => e.Definition).ToArray();

    internal Entry[] Snapshot()
    {
        lock (_gate) return [.. _entries.Values];
    }

    public ToolKit Register(ToolDefinition definition, Func<ToolCall, CancellationToken, Task<ToolResult>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        Add([new(definition, "local", definition.Function.Name, (_, call, token) => handler(call, token))]);
        return this;
    }

    public ToolKit Use(RequesterTools tools, params string[] names)
    {
        var available = tools.Definitions;
        Add(names.Select(name => new Entry(available.Single(d => d.Function.Name == name), "device", name,
            (_, call, token) => tools.InvokeAsync(call, token))).ToArray());
        return this;
    }

    public async Task ConnectAsync(string prefix, ToolServer server, IReadOnlySet<string> allowed, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(prefix)) throw new ArgumentException("Name this server.", nameof(prefix));
        var selected = new HashSet<string>(allowed, StringComparer.Ordinal);
        var entries = await server.ListAsync(ct);
        var additions = new List<Entry>();
        foreach (var tool in entries.Where(t => selected.Contains(t.Function.Name)))
        {
            var original = tool.Function.Name;
            var alias = prefix + "_" + original.Replace('.', '_');
            additions.Add(new(tool with { Function = tool.Function with { Name = alias } },
                server.Endpoint.AbsoluteUri, original, (exchange, call, token) =>
                    server.InvokeAsync(tool, call with { Function = call.Function with { Name = original } },
                        exchange.ToString("N"), token)));
        }
        if (additions.Count != selected.Count) throw new ArgumentException("Some selected tools are unavailable.");
        ct.ThrowIfCancellationRequested();
        Add(additions);
    }

    private void Add(IReadOnlyCollection<Entry> additions)
    {
        lock (_gate)
        {
            if (_entries.Count + additions.Count > 64) throw new ArgumentException("Select at most 64 tools.");
            var names = new HashSet<string>(_entries.Keys, StringComparer.OrdinalIgnoreCase);
            foreach (var entry in additions)
            {
                var function = entry.Definition.Function;
                ToolSchema.Validate(function.Parameters);
                if (entry.Definition.Type != "function" || function.Strict == true || !ValidId(function.Name, 64) ||
                    function.Description?.Length > 2048 || !names.Add(function.Name))
                    throw new ArgumentException("Use a unique, valid function name and supported schema.");
            }
            int size = _catalogBytes;
            foreach (var entry in additions)
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(entry.Definition, InferenceClient.Wire);
                if ((size += bytes.Length + 1) > 32768 || Sensitive(Encoding.UTF8.GetString(bytes), null))
                    throw new ArgumentException("Remove credentials and limit tool definitions to 32 KiB.");
            }
            // Commit the entire server at once, even if a remote tool name aliases an existing one.
            foreach (var entry in additions) _entries.Add(entry.Definition.Function.Name, entry);
            _catalogBytes = size;
        }
    }

    private static bool ValidId(string? value, int max) => value is { Length: > 0 } && value.Length <= max &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    internal static bool Sensitive(string text, string? key) =>
        key != null && text.Contains(key, StringComparison.Ordinal) ||
        text.Contains("igpu_", StringComparison.OrdinalIgnoreCase) || text.Contains("Bearer ", StringComparison.OrdinalIgnoreCase);

    internal static bool Sensitive(JsonElement value, string key) => value.ValueKind switch
    {
        JsonValueKind.String => Sensitive(value.GetString()!, key),
        JsonValueKind.Object => value.EnumerateObject().Any(p => Sensitive(p.Name, key) || Sensitive(p.Value, key)),
        JsonValueKind.Array => value.EnumerateArray().Any(v => Sensitive(v, key)),
        _ => false
    };

    internal static void Validate(ToolCall[] calls, Dictionary<string, Entry> enabled, string key)
    {
        if (calls.Length is 0 or > 16) throw new InvalidDataException("Invalid tool batch.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var call in calls)
        {
            if (call is not { Type: "function", Function: { Name: { }, Arguments: { } args } function } ||
                !ValidId(call.Id, 128) || !ids.Add(call.Id) || !enabled.TryGetValue(function.Name, out var entry) ||
                Encoding.UTF8.GetByteCount(args) > ToolSchema.ArgumentBytes || Sensitive(call.Id, key))
                throw new InvalidDataException("A requested action did not match the authorized tool contract.");
            var parsed = JsonElement.Parse(args, new() { AllowDuplicateProperties = false, MaxDepth = 10 });
            if (!ToolSchema.Matches(entry.Definition.Function.Parameters, parsed) || Sensitive(parsed, key))
                throw new InvalidDataException("Check the tool arguments and remove any credentials.");
        }
    }

    internal static void Validate(ToolResult? result, string callId, string key)
    {
        if (result?.ToolCallId != callId || result.Content == null || Sensitive(result.Content, key) ||
            result.Content.Contains("<|", StringComparison.Ordinal) || result.Content.Contains("<tool_", StringComparison.Ordinal) ||
            result.Content.Contains("</tool_", StringComparison.Ordinal) || result.Content.Contains("<tools>", StringComparison.Ordinal) ||
            result.Content.Contains("</tools>", StringComparison.Ordinal) ||
            Encoding.UTF8.GetByteCount(result.Content) > 32768)
            throw new InvalidDataException("Review the tool output before sharing it with the model.");
    }

    internal static string Fingerprint(IEnumerable<Entry> entries, bool allowTools) => Convert.ToHexString(
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            allowTools, tools = entries.Select(e => new { e.Definition, e.Origin, e.OriginalName })
        }, InferenceClient.Wire)));
}
