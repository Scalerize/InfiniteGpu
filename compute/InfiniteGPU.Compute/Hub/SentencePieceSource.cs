using System.Security.Cryptography;
using InfiniteGPU.Compute.Models;
using static InfiniteGPU.Compute.Models.SentencePieceVocabulary;

namespace InfiniteGPU.Compute.Hub;

public enum SentencePieceFolder : byte { Root, Tokenizer, Compatibility, Component }

public sealed record SentencePieceMapping(string Vocabulary, int Bytes, int Rows, int End, int? Padding,
    long EncoderVocabularyBytes)
{
    internal bool Valid(int limit) =>
        Vocabulary is PairedSentencePiece.Vocabulary or PairedSentencePiece.TargetVocabulary &&
        Bytes is > 0 && Bytes <= limit && Rows > 0 && (uint)End < (uint)Rows &&
        (!Padding.HasValue || (uint)Padding.Value < (uint)Rows) && EncoderVocabularyBytes is > 0 and <= int.MaxValue;
}

/// <summary>Source filenames are fixed by the tokenizer format. Every read uses the model's own immutable revision.</summary>
public sealed record SentencePieceSource(string Model, int ModelBytes, int ConfigBytes, int SpecialBytes, int AddedBytes,
    string Digest)
{
    public SentencePieceFolder Folder { get; init; }
    public string? ComponentFolder { get; init; }
    public SentencePieceMapping? Mapping { get; init; }

    internal static string Remote(SentencePieceFolder folder, string name, string? component = null) => folder switch
    {
        SentencePieceFolder.Root => name,
        SentencePieceFolder.Tokenizer => "tokenizer/" + name,
        SentencePieceFolder.Compatibility => "tokenizer-compat/" + name,
        SentencePieceFolder.Component when component != null && InfiniteGPU.Contracts.Models.HubReference.Relative(component) =>
            component + "/" + name,
        _ => throw new InvalidDataException("Invalid tokenizer directory.")
    };

    internal void Validate(int limit, long vocabularyBytes)
    {
        bool known = Mapping == null ? Names.Contains(Model) :
            Folder == SentencePieceFolder.Root && Model == PairedSentencePiece.Target && Mapping.Valid(limit) &&
            ConfigBytes == 0 && SpecialBytes == 0 && AddedBytes == 0;
        bool component = Folder == SentencePieceFolder.Component;
        if (!Enum.IsDefined(Folder) || !known || component != (ComponentFolder != null) ||
            component && !InfiniteGPU.Contracts.Models.HubReference.Relative(ComponentFolder!) ||
            ModelBytes < 1 || ConfigBytes < 0 || SpecialBytes < 0 || AddedBytes < 0 ||
            (long)ModelBytes + ConfigBytes + SpecialBytes + AddedBytes + (Mapping?.Bytes ?? 0L) > limit ||
            vocabularyBytes <= 0 || vocabularyBytes > limit || Digest is not { Length: 64 } || !Digest.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("Invalid SentencePiece source.");
    }

    internal byte[] Verify(byte[] content, long bytes)
    {
        if (content.LongLength != bytes || !Digest.Equals(Convert.ToHexStringLower(SHA256.HashData(content)),
            StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The converted vocabulary changed.");
        return content;
    }
}

public sealed partial record HubRevision
{
    public SentencePieceSource? SentencePiece { get; init; }
}
