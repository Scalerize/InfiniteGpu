using System.Security.Cryptography;
using InfiniteGPU.Compute.Models;
using static InfiniteGPU.Compute.Models.SentencePieceVocabulary;

namespace InfiniteGPU.Compute.Hub;

public enum SentencePieceFolder : byte { Root, Tokenizer, Compatibility }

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
    public SentencePieceMapping? Mapping { get; init; }

    internal static string Remote(SentencePieceFolder folder, string name) => folder switch
    {
        SentencePieceFolder.Root => name,
        SentencePieceFolder.Tokenizer => "tokenizer/" + name,
        SentencePieceFolder.Compatibility => "tokenizer-compat/" + name,
        _ => throw new InvalidDataException("Invalid tokenizer directory.")
    };

    internal void Validate(int limit, long vocabularyBytes)
    {
        bool known = Mapping == null ? Names.Contains(Model) :
            Folder == SentencePieceFolder.Root && Model == PairedSentencePiece.Target && Mapping.Valid(limit) &&
            ConfigBytes == 0 && SpecialBytes == 0 && AddedBytes == 0;
        if (!Enum.IsDefined(Folder) || !known || ModelBytes < 1 || ConfigBytes < 0 || SpecialBytes < 0 || AddedBytes < 0 ||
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

public sealed partial record PipelineBundle
{
    public SentencePieceSource? SentencePiece { get; init; }
}

public sealed partial record HubRevision
{
    public SentencePieceSource? SentencePiece { get; init; }
}

public sealed partial class HubClient
{
    // An ordinary checkpoint may package its entire tokenizer as a separate
    // component. Prefer a root vocabulary and never mix sidecars across folders.
    private static string? SentencePiecePrefix(IReadOnlyCollection<PipelineFile> sources)
    {
        if (sources.Any(f => f.Remote is "tokenizer.json" or "vocab.txt" or "vocab.json" ||
            Names.Contains(f.Remote))) return null;
        foreach (string prefix in new[] { "tokenizer/", "tokenizer-compat/" })
            if (sources.Any(f => f.Remote.StartsWith(prefix, StringComparison.Ordinal) &&
                Names.Contains(f.Remote[prefix.Length..]))) return prefix;
        return null;
    }

    private static bool PieceMetadata(string file) =>
        file is Config or Special or Added || Names.Contains(file);

    private async Task<PipelineBundle> BindSentencePieceAsync(PipelineBundle bundle, List<PipelineFile> files,
        HubReadPolicy policy, CancellationToken ct)
    {
        if (files.Any(f => f.Name == "tokenizer.json")) return bundle;
        string? name = Names.FirstOrDefault(n => files.Any(f => f.Name == n));
        if (name == null) return bundle;

        var remote = files.Single(f => f.Name == name).Remote;
        var folder = remote == name ? SentencePieceFolder.Root :
            remote == "tokenizer/" + name ? SentencePieceFolder.Tokenizer :
            remote == "tokenizer-compat/" + name ? SentencePieceFolder.Compatibility :
            throw new InvalidDataException("Unexpected SentencePiece folder.");
        var source = new SentencePieceSource(name, Length(name), Length(Config), Length(Special), Length(Added), "")
            { Folder = folder };
        var content = await ConvertSentencePieceAsync(bundle.Repository, bundle.Revision, source, policy.MaxMetadataBytes, ct);
        source = source with { Digest = Convert.ToHexStringLower(SHA256.HashData(content)) };
        source.Validate(policy.MaxMetadataBytes, content.Length);
        files.RemoveAll(f => Names.Contains(f.Name));
        files.Add(new("tokenizer.json", "tokenizer.json", content.Length, source.Digest) { Content = content });
        ValidateFiles(files, policy);
        return bundle with { Files = files, SentencePiece = source };

        int Length(string file)
        {
            if (files.SingleOrDefault(f => f.Name == file) is not { } entry) return 0;
            if (entry.Remote != SentencePieceSource.Remote(folder, file) || entry.Bytes <= 0 || entry.Bytes > policy.MaxMetadataBytes)
                throw new InvalidDataException("Unexpected SentencePiece source.");
            return checked((int)entry.Bytes);
        }
    }

    private async Task<byte[]> SentencePieceTokenizerAsync(HubRevision model, SentencePieceSource source, CancellationToken ct)
    {
        model.Validate();
        var content = await ConvertSentencePieceAsync(model.Repository, model.Commit, source, (int)model.VocabularyBytes, ct);
        return source.Verify(content, model.VocabularyBytes);
    }

    private async Task<byte[]> PipelineTokenizerAsync(PipelineBundle bundle, PipelineFile file, SentencePieceSource source,
        CancellationToken ct)
    {
        source.Validate(int.MaxValue, file.Bytes);
        if (file.Digest != source.Digest) throw new InvalidDataException("Unexpected SentencePiece digest.");
        var content = file.Content ?? await ConvertSentencePieceAsync(bundle.Repository, bundle.Revision, source, (int)file.Bytes, ct);
        return source.Verify(content, file.Bytes);
    }

    private async Task<byte[]> ConvertSentencePieceAsync(string repository, string revision, SentencePieceSource source,
        int limit, CancellationToken ct)
    {
        var location = HubLocation.Parse(repository);
        var model = await Read(source.Model, source.ModelBytes) ?? throw new InvalidDataException("Missing piece table.");
        if (source.Mapping is { } mapping)
        {
            var vocabulary = await Read(mapping.Vocabulary, mapping.Bytes)
                ?? throw new InvalidDataException("Missing target vocabulary.");
            return PairedSentencePiece.Decoder(model, vocabulary, mapping.Rows, mapping.End, mapping.Padding, limit, ct);
        }
        return Build(model, await Read(Config, source.ConfigBytes), await Read(Special, source.SpecialBytes),
            await Read(Added, source.AddedBytes), limit, ct);

        async Task<byte[]?> Read(string name, int length)
        {
            if (length == 0) return null;
            var bytes = await ReadFileAsync(location.Resolve(revision, SentencePieceSource.Remote(source.Folder, name)), length, ct);
            if (bytes.Length != length) throw new InvalidDataException("SentencePiece metadata changed.");
            return bytes;
        }
    }
}
