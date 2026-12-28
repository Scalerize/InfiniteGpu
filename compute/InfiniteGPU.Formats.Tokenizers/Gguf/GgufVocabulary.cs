using System.Text.Json;

namespace InfiniteGPU.Compute.Models;

/// <summary>Convert embedded GGUF vocabularies to the worker's existing tokenizer format.
/// Only known splitting and decoding operations are constructed, never a remote regex or chat template.</summary>
public static partial class GgufVocabulary
{
    private const string Prefix = "tokenizer.ggml.";
    private const string Question = @"(?i:'s|'t|'re|'ve|'m|'ll|'d)|[^\r\n\p{L}\p{N}]?\p{L}+|\p{N}| ?[^\s\p{L}\p{N}]+[\r\n]*|\s*[\r\n]+|\s+(?!\S)|\s+";
    private const string Combining = @"(?i:'s|'t|'re|'ve|'m|'ll|'d)|[^\r\n\p{L}\p{N}]?[\p{L}\p{M}]+|\p{N}| ?[^\s\p{L}\p{M}\p{N}]+[\r\n]*|\s*[\r\n]+|\s+(?!\S)|\s+";
    private const string Digits = @"(?i:'s|'t|'re|'ve|'m|'ll|'d)|[^\r\n\p{L}\p{N}]?\p{L}+|\p{N}{1,3}| ?[^\s\p{L}\p{N}]+[\r\n]*|\s*[\r\n]+|\s+(?!\S)|\s+";

    // The o200k family splits lower-case runs and acronyms differently, and
    // keeps contractions, combining marks and up to three digits together.
    private const string Upper = @"[\p{Lu}\p{Lt}\p{Lm}\p{Lo}\p{M}]";
    private const string Lower = @"[\p{Ll}\p{Lm}\p{Lo}\p{M}]";
    private const string Lead = @"[^\r\n\p{L}\p{N}]?";
    private const string End = @"(?i:'s|'t|'re|'ve|'m|'ll|'d)?";
    private const string O200K = Lead + Upper + "*" + Lower + "+" + End + "|" +
        Lead + Upper + "+" + Lower + "*" + End +
        @"|\p{N}{1,3}| ?[^\s\p{L}\p{N}]+[\r\n/]*|\s*[\r\n]+|\s+(?!\S)|\s+";

    public static byte[] Build(GgufHeader header, int limit, CancellationToken ct)
    {
        if (header.Values<string>(Prefix + "tokens") is not { Length: > 0 } tokens)
            throw new NotSupportedException(CheckpointMessages.MissingTokenizer);
        var kinds = header.Values<int>(Prefix + "token_type");
        if (kinds != null && kinds.Length != tokens.Length) throw GgufHeader.Invalid();
        if (header.Text(Prefix + "model") == "bert")
            return WordPiece(header, tokens, kinds, limit, ct);
        if (header.Text(Prefix + "model") is "llama" or "t5")
            return SentencePiece(header, tokens, kinds, limit, ct);
        if (header.Text(Prefix + "model") != "gpt2" || header.Values<string>(Prefix + "merges") is not { } merges)
            throw new NotSupportedException(CheckpointMessages.MissingTokenizer);
        int bos = header.Number(Prefix + "bos_token_id", -1), eos = header.Number(Prefix + "eos_token_id", -1);
        string? split = header.Text(Prefix + "pre");
        bool prefix = header.Flag(Prefix + "add_space_prefix");
        bool simple = split is "smollm" or "gpt-2" or "gpt2" or "default" or null;
        var level = new { type = "ByteLevel", add_prefix_space = prefix, trim_offsets = simple, use_regex = simple };
        using var json = new TokenizerJson(limit, ct);
        var writer = json.Writer;
        writer.WriteStartArray("added_tokens");
        for (int id = 0; id < tokens.Length; id++)
        {
            if (kinds?[id] is not (2 or 3 or 4) && id != bos && id != eos) continue;
            json.Added(new(id, tokens[id], kinds?[id] != 4 || id == bos || id == eos));
        }
        writer.WriteEndArray();
        if (header.Flag(Prefix + "normalizer.nfc", split is "qwen2" or "qwen3" or "qwen35"))
        {
            writer.WriteStartObject("normalizer");
            writer.WriteString("type", "NFC");
            writer.WriteEndObject();
        }
        writer.WritePropertyName("pre_tokenizer");
        if (simple && split != "smollm") JsonSerializer.Serialize(writer, level);
        else
        {
            writer.WriteStartObject();
            writer.WriteString("type", "Sequence");
            writer.WriteStartArray("pretokenizers");
            if (split == "smollm") JsonSerializer.Serialize(writer, new { type = "Digits", individual_digits = true });
            else JsonSerializer.Serialize(writer, new
                {
                    type = "Split", pattern = new { Regex = split switch
                    {
                        "qwen2" or "qwen3" => Question, "qwen35" => Combining, "llama-bpe" => Digits,
                        "gpt-4o" => O200K,
                        _ => throw new NotSupportedException("Unsupported GGUF pre-tokenizer.")
                    } },
                    behavior = "Isolated", invert = false
                });
            JsonSerializer.Serialize(writer, level);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        writer.WritePropertyName("decoder");
        JsonSerializer.Serialize(writer, level);
        json.PostProcessor(tokens, header.Flag(Prefix + "add_bos_token") ? bos : null,
            header.Flag(Prefix + "add_eos_token") ? eos : null, false);
        writer.WriteStartObject("model");
        writer.WriteString("type", "BPE");
        writer.WriteStartObject("vocab");
        var seen = new HashSet<string>(tokens.Length, StringComparer.Ordinal);
        for (int i = 0; i < tokens.Length; i++)
        {
            if (!seen.Add(tokens[i])) throw new InvalidDataException("Duplicate GGUF vocabulary entry.");
            writer.WriteNumber(tokens[i], i);
            if ((i & 4095) == 0) json.CheckSize();
        }
        writer.WriteEndObject();
        writer.WriteStartArray("merges");
        for (int i = 0; i < merges.Length; ++i)
        {
            string item = merges[i];
            int separator = item.IndexOf(' ');
            if (separator <= 0 || separator + 1 == item.Length) throw GgufHeader.Invalid();
            writer.WriteStartArray();
            writer.WriteStringValue(item.AsSpan(0, separator));
            writer.WriteStringValue(item.AsSpan(separator + 1));
            writer.WriteEndArray();
            if ((i & 4095) == 0) json.CheckSize();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
        return json.Finish();
    }
}
