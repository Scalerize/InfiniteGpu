using System.Globalization;
using System.Text.Json;

namespace InfiniteGPU.Compute.Models;

/// <summary>Strict UTF-8 symbol maps and explicit ID assignments shared by local tokenizers.</summary>
internal static class TokenMetadata
{
    internal static Dictionary<string, int> Vocabulary(ReadOnlySpan<byte> data, int size, CancellationToken ct)
    {
        var reader = new Utf8JsonReader(data);
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        var ids = new HashSet<int>();
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw Invalid();
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            ct.ThrowIfCancellationRequested();
            string key = reader.GetString()!;
            if (key.Length == 0 || !reader.Read() || reader.TokenType != JsonTokenType.Number ||
                !reader.TryGetInt32(out int id) || id < 0 || id >= size ||
                !result.TryAdd(key, id) || !ids.Add(id)) throw Invalid();
        }
        if (result.Count == 0 || reader.TokenType != JsonTokenType.EndObject || reader.Read()) throw Invalid();
        return result;
    }

    internal static void Additions(JsonElement root, JsonDocument? ids, Action<TokenizerSymbol> assign,
        CancellationToken ct)
    {
        if (ids != null)
            foreach (var property in ids.RootElement.EnumerateObject())
            {
                ct.ThrowIfCancellationRequested();
                assign(new(Number(property.Value), property.Name, false));
            }
        if (Property(root, "added_tokens_decoder") is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } decoder)
        {
            if (decoder.ValueKind != JsonValueKind.Object) throw Invalid();
            foreach (var property in decoder.EnumerateObject())
            {
                ct.ThrowIfCancellationRequested();
                if (!int.TryParse(property.Name, NumberStyles.None, CultureInfo.InvariantCulture, out int index)) throw Invalid();
                assign(ReadSymbol(property.Value, index, false));
            }
        }
    }

    internal static TokenizerSymbol ReadSymbol(JsonElement value, int index, bool special)
    {
        var content = value.ValueKind == JsonValueKind.String ? value : Property(value, "content");
        if (content.ValueKind != JsonValueKind.String || content.GetString() is not { Length: > 0 } symbol) throw Invalid();
        return new(index, symbol, special || Flag(value, "special"), Flag(value, "normalized"),
            Flag(value, "single_word"), Flag(value, "lstrip"), Flag(value, "rstrip"));
    }

    internal static JsonDocument? Parse(byte[]? data)
    {
        if (data == null) return null;
        var document = JsonDocument.Parse(data);
        if (document.RootElement.ValueKind == JsonValueKind.Object) return document;
        document.Dispose();
        throw Invalid();
    }

    internal static int Number(JsonElement item) => item.ValueKind == JsonValueKind.Number &&
        item.TryGetInt32(out int id) ? id : throw Invalid();

    internal static JsonElement Property(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) ? value : default;

    internal static bool Flag(JsonElement obj, string key, bool fallback = false) => Property(obj, key).ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null or JsonValueKind.Undefined => fallback,
        _ => throw Invalid()
    };

    private static InvalidDataException Invalid() => new("Invalid tokenizer symbols or ID assignments.");
}
