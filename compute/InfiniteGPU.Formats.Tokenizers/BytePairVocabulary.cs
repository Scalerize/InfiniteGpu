using System.Text;
using System.Text.Json;

namespace InfiniteGPU.Compute.Models;

/// <summary>Convert split byte-level BPE files to the same inert tokenizer operators on server and worker.</summary>
public static class BytePairVocabulary
{
    public static byte[] Build(byte[] vocab, byte[] merges, int limit, int vocabularySize = int.MaxValue,
        CancellationToken ct = default) => Build(vocab, merges, limit, vocabularySize, ct, null);

    internal static byte[] Build(byte[] vocab, byte[] merges, int limit, int vocabularySize,
        CancellationToken ct, string? maskToken)
    {
        if (vocab.Length == 0 || (long)vocab.Length + merges.Length > limit) throw Invalid();
        var vocabulary = TokenMetadata.Vocabulary(vocab, vocabularySize, ct);
        bool clip = vocabulary.ContainsKey("<|startoftext|>") && vocabulary.ContainsKey("<|endoftext|>");
        string[] specials = clip ? ["<|startoftext|>", "<|endoftext|>"] :
            ["<s>", "</s>", "<pad>", "<unk>", "<mask>", "<|endoftext|>"];
        if (maskToken != null && !specials.Contains(maskToken)) specials = [.. specials, maskToken];
        using var json = new TokenizerJson(limit, ct);
        var writer = json.Writer;
        writer.WriteStartArray("added_tokens");
        foreach (string content in specials)
            if (vocabulary.TryGetValue(content, out int id)) json.Added(new(id, content, true));
        writer.WriteEndArray();
        Operators(writer, vocabulary, clip);

        writer.WriteStartObject("model");
        writer.WriteString("type", "BPE");
        writer.WriteString("end_of_word_suffix", clip ? "</w>" : null);
        writer.WriteString("unk_token", clip ? "<|endoftext|>" : null);
        writer.WriteBoolean("fuse_unk", false);
        writer.WriteBoolean("byte_fallback", false);
        writer.WriteStartObject("vocab");
        foreach (var (symbol, id) in vocabulary)
        {
            json.CheckSize(symbol.Length);
            writer.WriteNumber(symbol, id);
        }
        writer.WriteEndObject();

        writer.WriteStartArray("merges");
        using var lines = new StreamReader(new MemoryStream(merges, writable: false), new UTF8Encoding(false, true));
        while (lines.ReadLine() is { } line)
        {
            if (line.Length == 0 || line.StartsWith("#version:", StringComparison.Ordinal)) continue;
            json.CheckSize(line.Length);
            int split = line.IndexOf(' ');
            if (split <= 0 || split == line.Length - 1) throw Invalid();
            string first = line[..split], second = line[(split + 1)..];
            if (!vocabulary.ContainsKey(first) || !vocabulary.ContainsKey(second) ||
                !vocabulary.ContainsKey(first + second)) throw Invalid();
            writer.WriteStartArray();
            writer.WriteStringValue(first);
            writer.WriteStringValue(second);
            writer.WriteEndArray();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
        return json.Finish();
    }

    private static InvalidDataException Invalid() => new("Invalid byte-level BPE vocabulary or merges.");

    private static void Operators(Utf8JsonWriter writer, IReadOnlyDictionary<string, int> vocabulary, bool clip)
    {
        object? normalizer = clip ? new
        {
            type = "Sequence",
            normalizers = new object[]
            {
                new { type = "NFC" },
                new { type = "Replace", pattern = new { Regex = @"\s+" }, content = " " },
                new { type = "Lowercase" }
            }
        } : null;
        var bytes = new { type = "ByteLevel", add_prefix_space = false, trim_offsets = true, use_regex = !clip };
        object pre = clip ? new
        {
            type = "Sequence",
            pretokenizers = new object[]
            {
                new { type = "Split", pattern = new { Regex = @"<\|startoftext\|>|<\|endoftext\|>|'s|'t|'re|'ve|'m|'ll|'d|[\p{L}]+|[\p{N}]|[^\s\p{L}\p{N}]+" },
                    behavior = "Removed", invert = true },
                bytes
            }
        } : bytes;
        string first = clip ? "<|startoftext|>" : "<s>", last = clip ? "<|endoftext|>" : "</s>";
        object? post = vocabulary.ContainsKey(first) && vocabulary.ContainsKey(last) ? new
        {
            type = "RobertaProcessing", cls = new object[] { first, vocabulary[first] },
            sep = new object[] { last, vocabulary[last] }, trim_offsets = true, add_prefix_space = false
        } : null;
        writer.WritePropertyName("normalizer");
        JsonSerializer.Serialize(writer, normalizer);
        writer.WritePropertyName("pre_tokenizer");
        JsonSerializer.Serialize(writer, pre);
        writer.WritePropertyName("post_processor");
        JsonSerializer.Serialize(writer, post);
        writer.WritePropertyName("decoder");
        JsonSerializer.Serialize(writer, bytes);
    }
}
