using System.Text.Json;

namespace InfiniteGPU.Pipelines.Runtime;

internal static class Configuration
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public static T Read<T>(string directory, string file = "config.json") where T : class
    {
        using var stream = File.OpenRead(Path.Combine(directory, file));
        return JsonSerializer.Deserialize<T>(stream, Options) ?? throw new InvalidDataException("Missing model metadata.");
    }

    public static T ReadOrDefault<T>(string directory, string file) where T : class, new() =>
        File.Exists(Path.Combine(directory, file)) ? Read<T>(directory, file) : new T();

    public static T ReadOrDefault<T>(JsonElement source) where T : class, new() =>
        source.ValueKind == JsonValueKind.Undefined ? new() :
        source.Deserialize<T>(Options) ?? throw new InvalidDataException("Invalid processor metadata.");
}
