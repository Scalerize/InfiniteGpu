using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Pipelines.Text;

/// <summary>ByT5 has a dense byte alphabet plus an optional checkpoint-specific vocabulary.</summary>
internal sealed class ByteTokenizer
{
    internal const int MaximumToken = 64;
    private readonly Dictionary<string, int> _special = new(StringComparer.Ordinal)
    {
        ["<pad>"] = 0, ["</s>"] = 1, ["<unk>"] = 2
    };

    internal ByteTokenizer(string directory, int vocabulary)
    {
        if (vocabulary < 259) throw Invalid();
        string file = Path.Combine(directory, LocalVocabulary.ByteConfiguration);
        if (!File.Exists(file)) return;
        using var stream = File.OpenRead(file);
        if (stream.Length is < 2 or > LocalVocabulary.ByteConfigurationLimit) throw Invalid();
        using var data = JsonDocument.Parse(stream, new() { MaxDepth = 8, AllowDuplicateProperties = false });
        var root = data.RootElement;
        if (root.GetProperty("tokenizer_class").GetString() != "ByT5Tokenizer" ||
            !root.TryGetProperty("added_tokens_decoder", out var tokens) || tokens.ValueKind != JsonValueKind.Object)
            throw Invalid();
        int count = 0;
        var ids = new HashSet<int>();
        foreach (var item in tokens.EnumerateObject())
        {
            var definition = item.Value;
            if (++count > 8192 || !int.TryParse(item.Name, NumberStyles.None, CultureInfo.InvariantCulture, out int id) ||
                id < 0 || id >= vocabulary || id is >= 3 and < 259 || !ids.Add(id) ||
                definition.GetProperty("content").GetString() is not { Length: >= 3 and <= MaximumToken } text ||
                text[0] != '<' || text[^1] != '>' || text.AsSpan(1, text.Length - 2).ContainsAny('<', '>') ||
                definition.GetProperty("lstrip").GetBoolean() || definition.GetProperty("rstrip").GetBoolean() ||
                definition.GetProperty("single_word").GetBoolean() ||
                (id < 3 ? !_special.TryGetValue(text, out int actual) || actual != id : !_special.TryAdd(text, id)))
                throw Invalid();
        }
    }

    internal long[] Encode(string value, int maximum)
    {
        if (maximum is < 1 or > 65536) throw new ArgumentOutOfRangeException(nameof(maximum));
        var tokens = new long[maximum];
        int count = 0;
        var text = value.AsSpan();
        var specials = _special.GetAlternateLookup<ReadOnlySpan<char>>();
        Span<byte> bytes = stackalloc byte[4];
        while (!text.IsEmpty && count < maximum - 1)
        {
            if (text[0] == '<' && text[..Math.Min(text.Length, MaximumToken)].IndexOf('>') is var end && end >= 2 &&
                specials.TryGetValue(text[..(end + 1)], out int id))
            {
                tokens[count++] = id;
                text = text[(end + 1)..];
                continue;
            }

            if (Rune.DecodeFromUtf16(text, out var rune, out int used) != OperationStatus.Done) throw Invalid();
            int length = rune.EncodeToUtf8(bytes);
            for (int i = 0; i < length && count < maximum - 1; i++) tokens[count++] = bytes[i] + 3;
            text = text[used..];
        }
        if (count == 0 || tokens[count - 1] != 1) tokens[count++] = 1;
        return tokens[..count];
    }

    private static InvalidDataException Invalid() => new("Unsupported byte vocabulary or token definition.");
}
