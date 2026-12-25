namespace InfiniteGPU.Compute.Models;

/// <summary>A sequence checkpoint can train separate source and target segmenters while
/// assigning embedding indices in an external vocabulary. Never feed native piece IDs
/// into a table indexed by the external vocabulary.</summary>
public static class PairedSentencePiece
{
    public const string Source = "source.spm";
    public const string Target = "target.spm";
    public const string Vocabulary = "vocab.json";
    public const string TargetVocabulary = "target_vocab.json";

    public sealed record Input(byte[] Json, int[] Rows, Dictionary<string, int> Languages)
    {
        public long[] Map(ReadOnlySpan<uint> ids, int eos, int? language = null)
        {
            int offset = language.HasValue ? 1 : 0;
            var result = new long[checked(ids.Length + 1 + offset)];
            if (language is int token) result[0] = token;
            for (int i = 0; i < ids.Length; i++)
            {
                if (ids[i] >= Rows.Length) throw new InvalidDataException("A source piece is not in the vocabulary.");
                result[i + offset] = Rows[ids[i]];
            }
            result[^1] = eos;
            return result;
        }
    }

    public static Input Encoder(byte[] source, byte[] vocabulary, int size, int limit, CancellationToken ct)
    {
        var model = SentencePieceReader.Read(source, ct);
        var map = TokenMetadata.Vocabulary(vocabulary, size, ct);
        int unknown = Unknown(model, map);
        var rows = new int[model.Tokens.Length];
        for (int i = 0; i < rows.Length; i++)
        {
            if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
            rows[i] = map.GetValueOrDefault(model.Tokens[i], unknown);
        }
        // Keep scores and tie-breaking in learned piece order. The outer decoder
        // controls the EOS of each window, independently of model training IDs.
        var raw = model with { Beginning = null, End = null };
        var languages = map.Where(pair => LanguageTag(pair.Key)).ToDictionary(StringComparer.Ordinal);
        return new(raw.Build(limit, ct), rows, languages);
    }

    internal static byte[] Decoder(byte[] target, byte[] vocabulary, int size, int eos, int? pad, int limit,
        CancellationToken ct)
    {
        var model = SentencePieceReader.Read(target, ct);
        var map = TokenMetadata.Vocabulary(vocabulary, size, ct);
        int unknown = Unknown(model, map);
        if (map.Count * 4L > limit || (uint)eos >= (uint)map.Count || pad is int fill && (uint)fill >= (uint)map.Count)
            throw new InvalidDataException("Target vocabulary does not cover the configured special tokens.");
        var words = new string[map.Count];
        var types = new int[map.Count];
        Array.Fill(types, (int)PieceKind.Normal);
        foreach (var (word, index) in map)
        {
            if (index >= words.Length) throw new InvalidDataException("Target vocabulary contains an index gap.");
            words[index] = word;
        }
        // Decoding never re-segments generated IDs. Keep target whitespace, byte fallback
        // and special symbols, including words found only in the joint token table.
        for (int i = 0; i < model.Tokens.Length; ++i)
        {
            if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
            if (map.TryGetValue(model.Tokens[i], out int id)) types[id] = model.Types![i];
        }
        types[unknown] = (int)PieceKind.Unknown;
        types[eos] = (int)PieceKind.Control;
        foreach (var (word, index) in map)
            if (LanguageTag(word)) types[index] = (int)PieceKind.Control;
        if (pad is int padding) types[padding] = (int)PieceKind.Control;
        var output = model with
        {
            Tokens = words, Types = types, Unknown = unknown, Beginning = null, End = eos,
            Scores = new float[map.Count], Unigram = true
        };
        return output.Build(limit, ct);
    }

    private static bool LanguageTag(string word) => word.Length > 4 &&
        word.StartsWith(">>", StringComparison.Ordinal) && word.EndsWith("<<", StringComparison.Ordinal);

    private static int Unknown(SentencePieceModel model, Dictionary<string, int> map)
    {
        if ((uint)model.Unknown >= (uint)model.Tokens.Length ||
            !map.TryGetValue(model.Tokens[model.Unknown], out int unknown))
            throw new InvalidDataException("The external vocabulary is missing the SentencePiece unknown token.");
        return unknown;
    }
}
