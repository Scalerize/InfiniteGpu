using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;

namespace InfiniteGPU.Compute.Models;

internal enum PieceKind { Normal = 1, Unknown, Control, UserDefined, Unused, Byte }

internal sealed record SentencePieceRules(bool Prefix, bool Collapse, bool EscapeSpaces, byte[]? CharacterMap,
    bool FirstSegmentOnly = false);

/// <summary>SentencePiece vocabulary shared by GGUF metadata and standalone ModelProto files.</summary>
internal sealed record SentencePieceModel(string[] Tokens, float[] Scores, int[]? Types, bool Unigram, int Unknown,
    int? Beginning, int? End, SentencePieceRules Rules, Dictionary<int, TokenizerSymbol>? Added = null,
    bool? ByteFallback = null)
{
    internal byte[] Build(int limit, CancellationToken ct)
    {
        using var json = new TokenizerJson(limit, ct);
        if (Tokens.Length < 1 || Tokens.Length != Scores.Length || Types != null && Types.Length != Tokens.Length ||
            (uint)Unknown >= (uint)Tokens.Length) throw Invalid();
        json.CheckSize(Tokens.Length * 4L);
        var index = new Dictionary<string, int>(Tokens.Length, StringComparer.Ordinal);
        int bytes = 0;
        var writer = json.Writer;
        writer.WriteStartArray("added_tokens");
        for (int i = 0; i < Tokens.Length; ++i)
        {
            if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
            string token = Tokens[i];
            if (token == null || !float.IsFinite(Scores[i]) || !index.TryAdd(token, i)) throw Invalid();
            var kind = Types == null ? Infer(token, i) : (PieceKind)Types[i];
            // Some GGUF exporters preserve an empty, unmergeable normal slot (for example a stripped BOM).
            if (kind is < PieceKind.Normal or > PieceKind.Byte || token.Length == 0 && (Unigram || kind != PieceKind.Normal))
                throw Invalid();
            if (kind == PieceKind.Byte)
            {
                if (!Octet(token)) throw Invalid();
                ++bytes;
            }
            if (Added?.ContainsKey(i) == true) continue;
            if (kind is PieceKind.Unknown or PieceKind.Control or PieceKind.UserDefined || i == Unknown || i == Beginning || i == End)
                json.Added(new(i, token, kind != PieceKind.UserDefined || i == Unknown || i == Beginning || i == End));
        }
        if (Added != null)
            foreach (var (id, symbol) in Added.OrderBy(p => p.Key))
            {
                if (id < 0 || id != symbol.Index || id < Tokens.Length && Tokens[id] != symbol.Content) throw Invalid();
                json.Added(symbol);
            }
        writer.WriteEndArray();
        if (bytes is not (0 or 256) || ByteFallback.HasValue && ByteFallback.Value != (bytes == 256))
            throw new InvalidDataException("A byte fallback vocabulary requires all 256 byte tokens.");
        WriteRules(json, bytes != 0);
        json.PostProcessor(Tokens, Beginning, End, true, Added, Unigram ? 0 : 1);
        writer.WriteStartObject("model");
        writer.WriteString("type", Unigram ? "Unigram" : "BPE");
        writer.WriteBoolean("byte_fallback", bytes != 0);
        if (Unigram)
        {
            writer.WriteNumber("unk_id", Unknown);
            writer.WriteStartArray("vocab");
            for (int i = 0; i < Tokens.Length; ++i)
            {
                json.CheckSize(Tokens[i].Length);
                writer.WriteStartArray();
                writer.WriteStringValue(Tokens[i]);
                writer.WriteNumberValue(Scores[i]);
                writer.WriteEndArray();
            }
            writer.WriteEndArray();
        }
        else
        {
            writer.WriteString("unk_token", Tokens[Unknown]);
            writer.WriteBoolean("fuse_unk", true);
            writer.WriteStartObject("vocab");
            for (int i = 0; i < Tokens.Length; ++i)
            {
                json.CheckSize(Tokens[i].Length);
                writer.WriteNumber(Tokens[i], i);
            }
            writer.WriteEndObject();
            SentencePieceMerges.Write(json, Tokens, Scores, index, ct);
        }
        writer.WriteEndObject();
        return json.Finish();
    }

    private PieceKind Infer(string token, int index) => index == Unknown ? PieceKind.Unknown :
        index == Beginning || index == End ? PieceKind.Control : Octet(token) ? PieceKind.Byte : PieceKind.Normal;

    private static bool Octet(string token) => token.Length == 6 && token.StartsWith("<0x", StringComparison.Ordinal) &&
        token[^1] == '>' && byte.TryParse(token.AsSpan(3, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out _) &&
        !char.IsAsciiLetterLower(token[3]) && !char.IsAsciiLetterLower(token[4]);

    internal static InvalidDataException Invalid() => new("Malformed SentencePiece vocabulary.");

    private void WriteRules(TokenizerJson json, bool bytes)
    {
        var w = json.Writer;
        w.WriteStartObject("normalizer");
        w.WriteString("type", "Sequence");
        w.WriteStartArray("normalizers");
        if (Rules.CharacterMap is { Length: > 0 } map)
        {
            if (map.Length < 8) throw Invalid();
            uint trie = BinaryPrimitives.ReadUInt32LittleEndian(map);
            if (trie < 4 || trie % 4 != 0 || trie >= map.Length - 4 || map[^1] != 0) throw Invalid();
            json.CheckSize(4L * ((map.Length + 2L) / 3));
            w.WriteStartObject();
            w.WriteString("type", "Precompiled");
            w.WriteBase64String("precompiled_charsmap", map);
            w.WriteEndObject();
        }
        bool split = Rules.Collapse && Rules.EscapeSpaces && !bytes;
        if (Rules.Collapse && !split)
        {
            JsonSerializer.Serialize(w, new { type = "Strip", strip_left = true, strip_right = true });
            JsonSerializer.Serialize(w, new { type = "Replace", pattern = new { Regex = " {2,}" }, content = " " });
        }
        if (!split && !Rules.FirstSegmentOnly)
        {
            if (Rules.Prefix) JsonSerializer.Serialize(w, new { type = "Prepend", prepend = Rules.EscapeSpaces ? "▁" : " " });
            if (Rules.EscapeSpaces) JsonSerializer.Serialize(w, new { type = "Replace", pattern = new { String = " " }, content = "▁" });
        }
        w.WriteEndArray();
        w.WriteEndObject();
        if (split)
        {
            var metaspace = new { type = "Metaspace", replacement = "▁", prepend_scheme = Rules.Prefix ? "always" : "never" };
            w.WriteStartObject("pre_tokenizer");
            w.WriteString("type", "Sequence");
            w.WriteStartArray("pretokenizers");
            JsonSerializer.Serialize(w, new { type = "WhitespaceSplit" });
            JsonSerializer.Serialize(w, metaspace);
            w.WriteEndArray();
            w.WriteEndObject();
            w.WritePropertyName("decoder");
            JsonSerializer.Serialize(w, metaspace);
            return;
        }
        if (Rules.FirstSegmentOnly)
        {
            w.WritePropertyName("pre_tokenizer");
            JsonSerializer.Serialize(w, new { type = "Metaspace", replacement = "▁", split = false,
                prepend_scheme = Rules.Prefix ? "first" : "never" });
        }
        w.WriteStartObject("decoder");
        w.WriteString("type", "Sequence");
        w.WriteStartArray("decoders");
        if (Rules.EscapeSpaces) JsonSerializer.Serialize(w, new { type = "Replace", pattern = new { String = "▁" }, content = " " });
        if (bytes) JsonSerializer.Serialize(w, new { type = "ByteFallback" });
        JsonSerializer.Serialize(w, new { type = "Fuse" });
        if (Rules.Prefix) JsonSerializer.Serialize(w, new { type = "Strip", content = " ", start = 1, stop = 0 });
        w.WriteEndArray();
        w.WriteEndObject();
    }
}
