using System.Security.Cryptography;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

public sealed record BytePairSource(int VocabBytes, int MergesBytes, string Digest)
{
    internal void Validate(int limit, long size)
    {
        if (VocabBytes <= 0 || MergesBytes < 0 || (long)VocabBytes + MergesBytes > limit ||
            size <= 0 || size > limit || Digest is not { Length: 64 } || !Digest.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("Invalid BPE tokenizer source.");
    }
}

public sealed partial record HubRevision
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BytePairSource? BytePairs { get; init; }
}

public sealed partial class HubClient
{
    private async Task<(BytePairSource Source, int Size)> BindBytePairsAsync(PipelineBundle bundle, List<PipelineFile> files,
        int vocabularySize, int limit, CancellationToken ct)
    {
        int vocab = Length("vocab.json"), merges = Length("merges.txt");
        var content = await ConvertBytePairsAsync(bundle.Repository, bundle.Revision, vocab, merges, vocabularySize, limit, ct);
        var source = new BytePairSource(vocab, merges, Convert.ToHexStringLower(SHA256.HashData(content)));
        source.Validate(limit, content.Length);
        return (source, content.Length);

        int Length(string name)
        {
            if (files.SingleOrDefault(f => f.Name == name) is not { } entry || entry.Remote != name ||
                entry.Bytes < 0 || entry.Bytes > limit) throw new NotSupportedException(TensorProgram.MissingTokenizer);
            return (int)entry.Bytes;
        }
    }

    private async Task<byte[]> BytePairTokenizerAsync(HubRevision model, BytePairSource source, CancellationToken ct)
    {
        model.Validate();
        var content = await ConvertBytePairsAsync(model.Repository, model.Commit, source.VocabBytes, source.MergesBytes,
            model.Config.VocabSize, model.ReadPolicy.MaxMetadataBytes, ct);
        if (content.LongLength != model.VocabularyBytes ||
            !source.Digest.Equals(Convert.ToHexStringLower(SHA256.HashData(content)), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The converted BPE vocabulary changed.");
        return content;
    }

    private async Task<byte[]> ConvertBytePairsAsync(string repository, string revision, int vocab, int merges,
        int size, int limit, CancellationToken ct)
    {
        if (vocab <= 0 || merges < 0 || (long)vocab + merges > limit)
            throw new InvalidDataException("BPE inputs exceed the vocabulary budget.");
        var location = HubLocation.Parse(repository);
        return BytePairVocabulary.Build(await Read("vocab.json", vocab), await Read("merges.txt", merges), limit, size, ct);

        async Task<byte[]> Read(string file, int length)
        {
            if (length == 0) return [];
            var bytes = await ReadFileAsync(location.Resolve(revision, file), length, ct);
            if (bytes.Length != length) throw new InvalidDataException("BPE metadata changed.");
            return bytes;
        }
    }
}
