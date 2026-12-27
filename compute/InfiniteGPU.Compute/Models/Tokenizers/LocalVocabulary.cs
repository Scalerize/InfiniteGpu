using System.Text.Json;
using InfiniteGPU.Compute.Hub;

namespace InfiniteGPU.Compute.Models;

/// <summary>Convert split local vocabulary files to the same data-only tokenizer staged by the Hub client.</summary>
public static class LocalVocabulary
{
    internal const string Compatibility = "tokenizer-compat/";
    public const string ByteConfiguration = "tokenizer_2.config.json";
    public const int ByteConfigurationLimit = 2 << 20;
    internal const string ByteConfigurationSource = "tokenizer_2/tokenizer_config.json";

    /// <summary>Numbered components use deterministic local file names independent
    /// of repository paths. A missing additional vocabulary must never fall back
    /// to the first encoder's tokenizer.</summary>
    public static string JsonName(int index, int count)
    {
        if (count is < 1 or > 32 || index < 1 || index > count)
            throw new InvalidDataException("Invalid vocabulary component.");
        return index == 1 ? "tokenizer.json" : FormattableString.Invariant($"tokenizer_{index}.json");
    }

    internal static bool Additional(string name) =>
        name.Length is 16 or 17 && name.StartsWith("tokenizer_", StringComparison.Ordinal) &&
        name.EndsWith(".json", StringComparison.Ordinal) &&
        int.TryParse(name.AsSpan(10, name.Length - 15), System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out int index) &&
        index is > 1 and <= 32 && name == JsonName(index, index);

    public static string? JsonPath(string directory)
    {
        string path = Path.Combine(directory, "tokenizer.json");
        if (File.Exists(path)) return path;
        var fallback = Path.Combine(directory, Compatibility + "tokenizer.json");
        return File.Exists(fallback) ? fallback : null;
    }

    public static byte[] Build(string directory, HubReadPolicy? policy = null, int vocabularySize = int.MaxValue,
        CancellationToken ct = default) => Build(directory, policy, vocabularySize, ct, null);

    public static byte[] Build(string directory, HubReadPolicy? policy, int vocabularySize,
        CancellationToken ct, string? maskToken)
    {
        int limit = (policy ?? new()).MaxMetadataBytes;
        int remaining = limit;
        if (JsonPath(directory) is { } selected) return ReadFile(selected);
        if (SentencePieceVocabulary.FromDirectory(directory, policy, ct) is { } pieces) return pieces;
        if (File.Exists(Path.Combine(directory, "merges.txt")))
            return BytePairVocabulary.Build(Read("vocab.json"), Read("merges.txt"), limit, vocabularySize, ct, maskToken);
        if (!File.Exists(Path.Combine(directory, "vocab.txt")))
            throw new NotSupportedException("Missing tokenizer.json or tokenizer vocabulary files.");
        byte[]? config = File.Exists(Path.Combine(directory, "tokenizer_config.json")) ? Read("tokenizer_config.json") : null;
        return WordPiece(Read("vocab.txt"), config, limit, vocabularySize, ct, maskToken);

        byte[] Read(string name) => ReadFile(Path.Combine(directory, name));

        byte[] ReadFile(string path)
        {
            ct.ThrowIfCancellationRequested();
            using var stream = File.OpenRead(path);
            if (stream.Length > remaining || stream.Length == 0 && Path.GetFileName(path) == "tokenizer.json")
                throw new InvalidDataException("Invalid tokenizer size or metadata budget.");
            remaining -= (int)stream.Length;
            byte[] data = GC.AllocateUninitializedArray<byte>((int)stream.Length);
            stream.ReadExactly(data);
            return data;
        }
    }

    private static byte[] WordPiece(byte[] words, byte[]? options, int limit, int size,
        CancellationToken ct, string? maskToken)
    {
        var vocabulary = new Dictionary<string, int>(StringComparer.Ordinal);
        using var reader = new StreamReader(new MemoryStream(words, writable: false));
        while (reader.ReadLine() is { } token)
        {
            if ((vocabulary.Count & 4095) == 0) ct.ThrowIfCancellationRequested();
            if (vocabulary.Count >= size || !vocabulary.TryAdd(token, vocabulary.Count))
                throw new InvalidDataException("Invalid WordPiece vocabulary.");
        }
        bool lowercase = true;
        if (options != null)
        {
            using var config = JsonDocument.Parse(options);
            if (config.RootElement.TryGetProperty("do_lower_case", out var option)) lowercase = option.GetBoolean();
        }
        return WordPiece(vocabulary, lowercase, limit, maskToken);
    }

    internal static byte[] WordPiece(Dictionary<string, int> vocabulary, bool lowercase, int limit, string? maskToken = null)
    {
        if (!vocabulary.ContainsKey("[SEP]") || !vocabulary.ContainsKey("[CLS]") || !vocabulary.ContainsKey("[UNK]"))
            throw new InvalidDataException("Incomplete WordPiece vocabulary.");
        string[] specials = ["[UNK]", "[CLS]", "[SEP]", "[PAD]", "[MASK]"];
        if (maskToken != null && !specials.Contains(maskToken)) specials = [.. specials, maskToken];
        var added = specials.Where(vocabulary.ContainsKey)
            .Select(content => new { id = vocabulary[content], content, single_word = false, lstrip = false, rstrip = false,
                normalized = false, special = true });
        byte[] result = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = "1.0", added_tokens = added,
            normalizer = new { type = "BertNormalizer", clean_text = true, handle_chinese_chars = true,
                strip_accents = (bool?)null, lowercase },
            pre_tokenizer = new { type = "BertPreTokenizer" },
            post_processor = new { type = "BertProcessing", sep = new object[] { "[SEP]", vocabulary["[SEP]"] },
                cls = new object[] { "[CLS]", vocabulary["[CLS]"] } },
            decoder = new { type = "WordPiece", prefix = "##", cleanup = true },
            model = new { type = "WordPiece", unk_token = "[UNK]", continuing_subword_prefix = "##",
                max_input_chars_per_word = 100, vocab = vocabulary }
        });
        if (result.Length > limit) throw new InvalidDataException("Tokenizer exceeds the metadata budget.");
        return result;
    }
}
