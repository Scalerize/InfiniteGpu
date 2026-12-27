namespace InfiniteGPU.Contracts.Models;

/// <summary>Identifies the tokenizer for a bounded output. It contains neither
/// the prompt nor an executable reference. Paths come from the pinned graph.</summary>
public sealed record TokenDecoder(string ClassName, string Sha256, string ConfigSha256, int VocabSize,
    int MaxNewTokens, int Version = 1)
{
    public bool IsValid() =>
        Version == 1 && MaxNewTokens is >= 1 and <= 128 && VocabSize > 0 &&
        ClassName is { Length: > 0 and <= 128 } && char.IsAsciiLetter(ClassName[0]) &&
        ClassName.All(c => c == '_' || char.IsAsciiLetterOrDigit(c)) && Digest(Sha256) && Digest(ConfigSha256);

    private static bool Digest(string value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);
}

public sealed record PinnedTokenDecoder(string Repository, string Revision, string File, string Digest,
    TokenDecoder Decoder);
