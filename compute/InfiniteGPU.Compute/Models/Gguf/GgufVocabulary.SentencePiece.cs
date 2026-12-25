namespace InfiniteGPU.Compute.Models;

public static partial class GgufVocabulary
{
    private static byte[] SentencePiece(GgufHeader header, string[] tokens, int[]? kinds, int limit, CancellationToken ct)
    {
        if (header.Values<float>(Prefix + "scores") is not { } scores || scores.Length != tokens.Length)
            throw new NotSupportedException("The GGUF SentencePiece vocabulary needs one score per token.");
        bool unigram = header.Text(Prefix + "model") == "t5";
        int unknown = Token("unknown_token_id", PieceKind.Unknown, "<unk>");
        int bos = Token("bos_token_id", PieceKind.Control, "<s>");
        int eos = Token("eos_token_id", PieceKind.Control, "</s>");
        var rules = new SentencePieceRules(header.Flag(Prefix + "add_space_prefix", true),
            header.Flag(Prefix + "remove_extra_whitespaces", unigram), true,
            header.Values<byte>(Prefix + "precompiled_charsmap"));
        return new SentencePieceModel(tokens, scores, kinds, unigram, unknown,
            header.Flag(Prefix + "add_bos_token", !unigram && bos >= 0) ? bos : null,
            header.Flag(Prefix + "add_eos_token", unigram && eos >= 0) ? eos : null, rules)
            .Build(limit, ct);

        int Token(string field, PieceKind kind, string symbol)
        {
            if (header.Fields.TryGetValue(Prefix + field, out var value))
                return value is (long)uint.MaxValue ? -1 : header.Number(Prefix + field);
            int found = Array.IndexOf(tokens, symbol);
            if (found >= 0 || kind != PieceKind.Unknown || kinds == null) return found;
            return Array.IndexOf(kinds, (int)kind);
        }
    }
}
