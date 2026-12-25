using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Models;
using static InfiniteGPU.Compute.Models.PairedSentencePiece;

namespace InfiniteGPU.Compute.Hub;

public sealed partial class HubClient
{
    /// <summary>Validate both independent segmenters at selection. An encoder stage uses its
    /// source table and index map, while a decoder leader reconstructs only the target vocabulary.</summary>
    private async Task<PipelineBundle> BindPairedVocabularyAsync(PipelineBundle bundle, List<PipelineFile> files,
        JsonElement config, HubReadPolicy policy, CancellationToken ct)
    {
        if (files.Any(f => f.Name == "tokenizer.json"))
        {
            files.RemoveAll(f => f.Name is Source or Target or TargetVocabulary);
            return bundle with { Files = files };
        }
        var source = Required(Source);
        var target = Required(Target);
        var vocabulary = Required(Vocabulary);
        int rows = config.GetProperty("vocab_size").GetInt32();
        int targetRows = config.GetProperty("decoder_vocab_size").GetInt32();
        bool separate = targetRows != rows || files.Any(f => f.Name == TargetVocabulary);
        if (!separate && files.Any(f => f.Name == SentencePieceVocabulary.Config))
        {
            using var settings = JsonDocument.Parse(await Read(Required(SentencePieceVocabulary.Config)));
            separate = settings.RootElement.TryGetProperty("separate_vocabs", out var option) && option.ValueKind == JsonValueKind.True;
        }
        var targetVocabulary = separate ? Required(TargetVocabulary) : vocabulary;
        int eos = config.GetProperty("eos_token_id").GetInt32();
        int? pad = config.TryGetProperty("pad_token_id", out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt32(out int id) ? id : null;
        var tokens = await Read(vocabulary);
        var encoder = Encoder(await Read(source), tokens, rows, policy.MaxMetadataBytes, ct);
        if (targetVocabulary != vocabulary) tokens = await Read(targetVocabulary);
        var content = Decoder(await Read(target), tokens, targetRows, eos, pad, policy.MaxMetadataBytes, ct);
        var pieces = new SentencePieceSource(Target, (int)target.Bytes, 0, 0, 0,
            Convert.ToHexStringLower(SHA256.HashData(content)))
        {
            Mapping = new(targetVocabulary.Name, (int)targetVocabulary.Bytes, targetRows, eos, pad,
                encoder.Json.LongLength + (long)encoder.Rows.Length * sizeof(int))
        };
        pieces.Validate(policy.MaxMetadataBytes, content.Length);
        files.RemoveAll(f => f.Name is Target or TargetVocabulary);
        files.Add(new("tokenizer.json", "tokenizer.json", content.Length, pieces.Digest) { Content = content });
        ValidateFiles(files, policy);
        return bundle with { Files = files, SentencePiece = pieces };

        PipelineFile Required(string name) =>
            files.SingleOrDefault(f => f.Name == name) is { } item && item.Remote == name &&
            item.Bytes > 0 && item.Bytes <= policy.MaxMetadataBytes ? item :
                throw new NotSupportedException($"Paired SentencePiece requires a valid {name} in the selected checkpoint.");

        async Task<byte[]> Read(PipelineFile file)
        {
            var bytes = await ReadFileAsync(Address(bundle, file), (int)file.Bytes, ct);
            if (bytes.LongLength != file.Bytes) throw new InvalidDataException("A paired vocabulary changed.");
            return bytes;
        }
    }
}
