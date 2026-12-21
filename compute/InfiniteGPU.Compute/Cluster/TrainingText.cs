using System.Text;
using System.Text.Json;

namespace InfiniteGPU.Compute.Cluster;

/// <summary>Inline text is one sequence. A file is a stream of independent, bounded UTF-8 records.</summary>
public static class TrainingText
{
    public const int RecordBytes = 128 * 1024;
    public const long MaxFileBytes = 1024L * 1024 * 1024;
    public static long ScratchBytes(long bytes) => bytes == 0 ? 0 : checked(8 * bytes + 1048576);

    public static string ParseLine(string input, bool jsonLines)
    {
        if (input.Length > RecordBytes || Encoding.UTF8.GetByteCount(input) > RecordBytes)
            throw new InvalidDataException("A training example exceeds 128 KiB.");
        if (!jsonLines) return input;
        try
        {
            using var json = JsonDocument.Parse(input, new JsonDocumentOptions { MaxDepth = 16 });
            var value = json.RootElement;
            if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("text", out var text)) value = text;
            if (value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()))
                return value.GetString()!;
        }
        catch (JsonException) { }
        throw new InvalidDataException("Use one JSON string or object with a text field per line.");
    }

    public static IEnumerable<string> Inline(string text, bool jsonLines)
    {
        if (!jsonLines) { yield return text; yield break; }
        using var lines = new StringReader(text);
        while (lines.ReadLine() is { } line)
            if (!string.IsNullOrWhiteSpace(line)) yield return ParseLine(line, true);
    }
}
