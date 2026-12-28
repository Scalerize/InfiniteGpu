namespace InfiniteGPU.Compute.Models;

public static partial class GgufVocabulary
{
    // GGUF WordPiece marks word starts with U+2581 instead of marking continuations with ##.
    // Preserve the original index of every entry and verify controls even on older exports
    // that use the legacy spelling "seperator_token_id".
    private static byte[] WordPiece(GgufHeader header, string[] tokens, int[]? kinds, int limit, CancellationToken ct)
    {
        var words = new Dictionary<string, int>(tokens.Length, StringComparer.Ordinal);
        bool phantom = tokens.Any(t => t.StartsWith('▁'));
        for (int id = 0; id < tokens.Length; id++)
        {
            if ((id & 4095) == 0) ct.ThrowIfCancellationRequested();
            string token = tokens[id];
            if (phantom && kinds?[id] is not (2 or 3 or 4) &&
                !(token.StartsWith('[') && token.EndsWith(']')))
                token = token.StartsWith('▁') ? token[1..] : "##" + token;
            if (token.Length == 0 || !words.TryAdd(token, id)) throw GgufHeader.Invalid();
        }
        Verify("unknown", "[UNK]");
        Verify("cls", "[CLS]");
        Verify("separator", "[SEP]");
        Verify("seperator", "[SEP]");
        Verify("padding", "[PAD]");
        Verify("mask", "[MASK]");
        return LocalVocabulary.WordPiece(words, header.Flag(Prefix + "do_lower_case", true), limit);

        void Verify(string field, string token)
        {
            int id = header.Number(Prefix + field + "_token_id", -1);
            if (id != -1 && (!words.TryGetValue(token, out int actual) || actual != id)) throw GgufHeader.Invalid();
        }
    }
}
