using System.Text.Json;

namespace InfiniteGPU.Compute.Speech;

/// <summary>Language codes are data from the pinned checkpoint. The same spelling is accepted
/// at admission and when the isolated decoder resolves a local token ID.</summary>
public static class SpeechLanguages
{
    internal static string[]? Names(JsonElement settings, int vocabulary)
    {
        if (!settings.TryGetProperty("lang_to_id", out var map) || map.ValueKind == JsonValueKind.Null) return null;
        if (map.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid language map.");
        var tokens = map.Deserialize<Dictionary<string, int>>()!;
        return Tokens(tokens, vocabulary)?.Keys.ToArray();
    }

    public static Dictionary<string, int>? Tokens(Dictionary<string, int>? source, int vocabulary)
    {
        if (source is not { Count: > 0 }) return null;
        var result = new Dictionary<string, int>(source.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, id) in source)
        {
            string key = Code(name);
            if (key.Length == 0 || key.Any(char.IsControl) || (uint)id >= (uint)vocabulary ||
                result.TryGetValue(key, out int other) && other != id)
                throw new InvalidDataException("Invalid speech language token.");
            result[key] = id;
        }
        return result;
    }

    public static string Code(string name)
    {
        var key = name.Trim();
        return key.Length >= 4 && key.StartsWith("<|", StringComparison.Ordinal) && key.EndsWith("|>", StringComparison.Ordinal)
            ? key[2..^2] : key;
    }

    public static int Index(string[]? languages, JsonElement value)
    {
        if (languages == null || value.ValueKind != JsonValueKind.String) return -1;
        string code = Code(value.GetString()!);
        return code.Length == 0 ? -1 : Array.FindIndex(languages, item =>
            Code(item).Equals(code, StringComparison.OrdinalIgnoreCase));
    }
}
