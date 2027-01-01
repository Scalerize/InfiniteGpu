using System.Text;
using System.Text.Json;

namespace InfiniteGPU.Contracts.Models;

/// <summary>A bounded, local subset of JSON Schema. Validation never resolves references
/// and never interprets arbitrary regular expressions provided by a client.</summary>
public static class ToolSchema
{
    private const int MaxDepth = 6;
    private const int MaxProperties = 64;
    public const int ArgumentBytes = 16 * 1024;

    private static ArgumentException Invalid() => new("Supply a bounded object schema with typed properties, required names and no references or unsupported constraints.");

    public static void Validate(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("type", out var type) ||
            type.ValueKind != JsonValueKind.String || !type.ValueEquals("object"u8)) throw Invalid();
        Check(schema, 0);
    }

    private static void Check(JsonElement schema, int depth)
    {
        if (depth > MaxDepth || schema.ValueKind != JsonValueKind.Object ||
            !schema.TryGetProperty("type", out var kind) || kind.ValueKind != JsonValueKind.String ||
            kind.GetString() is not ("object" or "array" or "string" or "integer" or "number" or "boolean" or "null"))
            throw Invalid();
        string? type = kind.GetString();
        bool properties = schema.TryGetProperty("properties", out var fields);
        if (properties && fields.ValueKind != JsonValueKind.Object ||
            type == "array" && !schema.TryGetProperty("items", out _)) throw Invalid();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var member in schema.EnumerateObject())
        {
            if (!seen.Add(member.Name)) throw Invalid();
            var value = member.Value;
            switch (member.Name)
            {
                case "type": break;
                case "description" or "title" when value.ValueKind == JsonValueKind.String &&
                    value.GetString() is { Length: <= 2048 }: break;
                case "properties" when type == "object":
                    var names = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var property in value.EnumerateObject())
                    {
                        if (property.Name.Length is 0 or > 128 || property.Name.Any(char.IsControl) ||
                            !names.Add(property.Name) || names.Count > MaxProperties) throw Invalid();
                        Check(property.Value, depth + 1);
                    }
                    break;
                case "required" when type == "object" && value.ValueKind == JsonValueKind.Array:
                    var required = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var item in value.EnumerateArray())
                        if (!properties || item.ValueKind != JsonValueKind.String || !required.Add(item.GetString()!) ||
                            !fields.TryGetProperty(item.GetString()!, out _)) throw Invalid();
                    break;
                case "additionalProperties" when type == "object" && value.ValueKind == JsonValueKind.False: break;
                case "items" when type == "array":
                    Check(value, depth + 1);
                    break;
                case "enum" when type is not ("object" or "array") && value.ValueKind == JsonValueKind.Array &&
                    value.GetArrayLength() is > 0 and <= MaxProperties:
                    foreach (var item in value.EnumerateArray())
                        if (!MatchesType(type, item)) throw Invalid();
                    break;
                case "minItems" or "maxItems" when type == "array":
                case "minLength" or "maxLength" when type == "string":
                    if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int size) || size < 0)
                        throw Invalid();
                    break;
                case "minimum" or "maximum" when type is "integer" or "number":
                    if (value.ValueKind != JsonValueKind.Number || !value.TryGetDecimal(out _)) throw Invalid();
                    break;
                default: throw Invalid();
            }
        }
        if (Inverted(schema, "minimum", "maximum") || Inverted(schema, "minLength", "maxLength") ||
            Inverted(schema, "minItems", "maxItems")) throw Invalid();
    }

    private static bool Inverted(JsonElement schema, string lower, string upper) =>
        schema.TryGetProperty(lower, out var min) && schema.TryGetProperty(upper, out var max) &&
        min.GetDecimal() > max.GetDecimal();

    private static bool MatchesType(string? type, JsonElement value) => type switch
    {
        "object" => value.ValueKind == JsonValueKind.Object,
        "array" => value.ValueKind == JsonValueKind.Array,
        "string" => value.ValueKind == JsonValueKind.String,
        "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
        "number" => value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out _),
        "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "null" => value.ValueKind == JsonValueKind.Null,
        _ => false
    };

    private static bool Within(JsonElement schema, decimal value, string lower, string upper) =>
        (!schema.TryGetProperty(lower, out var min) || value >= min.GetDecimal()) &&
        (!schema.TryGetProperty(upper, out var max) || value <= max.GetDecimal());

    // Called only for a declaration that has passed Validate. Even the default object shape is closed.
    public static bool Matches(JsonElement schema, JsonElement value)
    {
        if (!MatchesType(schema.GetProperty("type").GetString(), value)) return false;
        if (schema.TryGetProperty("enum", out var variants))
        {
            bool found = false;
            foreach (var variant in variants.EnumerateArray())
                if (JsonElement.DeepEquals(variant, value)) { found = true; break; }
            if (!found) return false;
        }
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                bool properties = schema.TryGetProperty("properties", out var fields);
                if (schema.TryGetProperty("required", out var required))
                    foreach (var name in required.EnumerateArray())
                        if (!value.TryGetProperty(name.GetString()!, out _)) return false;
                foreach (var field in value.EnumerateObject())
                    if (!properties || !fields.TryGetProperty(field.Name, out var property) ||
                        !Matches(property, field.Value)) return false;
                break;
            case JsonValueKind.Array:
                if (!Within(schema, value.GetArrayLength(), "minItems", "maxItems")) return false;
                var itemSchema = schema.GetProperty("items");
                foreach (var item in value.EnumerateArray())
                    if (!Matches(itemSchema, item)) return false;
                break;
            case JsonValueKind.String:
                var length = 0;
                foreach (var _ in value.GetString()!.EnumerateRunes()) ++length;
                return Within(schema, length, "minLength", "maxLength");
            case JsonValueKind.Number:
                return Within(schema, value.GetDecimal(), "minimum", "maximum");
        }
        return true;
    }
}
