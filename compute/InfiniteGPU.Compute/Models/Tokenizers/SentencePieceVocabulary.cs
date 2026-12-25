using InfiniteGPU.Compute.Hub;

namespace InfiniteGPU.Compute.Models;

/// <summary>Convert a data-only ModelProto and its optional Hub token assignments to tokenizer.json.</summary>
public static class SentencePieceVocabulary
{
    internal const string Config = "tokenizer_config.json";
    internal const string Special = "special_tokens_map.json";
    internal const string Added = "added_tokens.json";

    internal static readonly IReadOnlyList<string> Names =
        ["tokenizer.model", "spiece.model", "sentencepiece.bpe.model", "sentencepiece.model", "tokenizer.model.v3"];

    public static byte[]? FromDirectory(string directory, HubReadPolicy? policy = null, CancellationToken ct = default)
    {
        int limit = (policy ?? new()).MaxMetadataBytes;
        int remaining = limit;
        foreach (var name in Names)
            if (Read(name) is { } model)
                return Build(model, Read(Config), Read(Special), Read(Added), limit, ct);
        return null;

        byte[]? Read(string file)
        {
            ct.ThrowIfCancellationRequested();
            string path = Path.Combine(directory, file);
            if (!File.Exists(path)) return null;
            using var stream = File.OpenRead(path);
            if (stream.Length > remaining) throw new InvalidDataException("Tokenizer exceeds the metadata budget.");
            remaining -= (int)stream.Length;
            byte[] content = GC.AllocateUninitializedArray<byte>((int)stream.Length);
            stream.ReadExactly(content);
            return content;
        }
    }

    internal static byte[] Build(byte[] model, byte[]? config, byte[]? special, byte[]? added, int limit, CancellationToken ct)
    {
        var table = SentencePieceReader.Read(model, ct);
        return SentencePieceOptions.Apply(table, config, special, added, limit, ct).Build(limit, ct);
    }
}
