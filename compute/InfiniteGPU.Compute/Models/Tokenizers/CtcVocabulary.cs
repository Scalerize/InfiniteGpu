using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using static InfiniteGPU.Compute.Models.TokenMetadata;

namespace InfiniteGPU.Compute.Models;

/// <summary>Decode a CTC head only when every non-blank logit has an unambiguous output symbol.</summary>
public sealed class CtcVocabulary
{
    public const string Missing = "Speech recognition needs a complete CTC vocabulary matching the model's output. " +
        "Select a checkpoint with vocab.json or a compatible tokenizer.json.";
    private readonly Dictionary<int, string> _tokens;
    private readonly string _delimiter;
    private readonly string _replacement;
    private readonly string _bos;
    private readonly string _eos;
    private readonly bool _lowercase;

    private CtcVocabulary(Dictionary<int, string> tokens, JsonElement options, JsonElement decoder)
    {
        _tokens = tokens;
        _delimiter = Value(options, "word_delimiter_token") ?? Value(decoder, "word_delimiter_token") ?? "|";
        _replacement = Value(options, "replace_word_delimiter_char") ?? " ";
        _bos = Value(options, "bos_token") ?? "<s>";
        _eos = Value(options, "eos_token") ?? "</s>";
        _lowercase = Flag(options, "do_lower_case");
    }

    public static CtcVocabulary Read(int size, int blank, byte[]? vocabulary, byte[]? tokenizer,
        byte[]? settings, byte[]? added, CancellationToken ct)
    {
        if (size < 1 || (uint)blank >= size) throw Invalid();
        using var config = Parse(settings);
        using var extras = Parse(added);
        var options = config?.RootElement ?? default;
        string? language = Value(options, "target_lang");
        using var table = Parse(vocabulary == null ? tokenizer : language != null ? vocabulary : null);
        var fast = vocabulary == null ? table?.RootElement ?? default : default;
        var decoder = Property(fast, "decoder");
        if (decoder.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) &&
            Value(decoder, "type") != "CTC") throw Invalid();
        // A standalone flat dictionary can be checked in a single pass without building a JSON tree.
        ReadOnlySpan<byte> raw = vocabulary;
        if (table != null)
        {
            var source = vocabulary == null ? Property(Property(fast, "model"), "vocab") : table.RootElement;
            if (language != null && Property(source, language) is { ValueKind: JsonValueKind.Object } selected)
                source = selected;
            if (source.ValueKind != JsonValueKind.Object) throw Invalid();
            raw = JsonMarshal.GetRawUtf8Value(source);
        }
        var symbols = Vocabulary(raw, size, ct);
        var ids = symbols.ToDictionary(p => p.Value, p => p.Key);
        Additions(options, extras, Assign, ct);
        if (Property(fast, "added_tokens") is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } extra)
        {
            if (extra.ValueKind != JsonValueKind.Array) throw Invalid();
            foreach (var token in extra.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                Assign(ReadSymbol(token, Number(Property(token, "id")), false));
            }
        }
        if (ids.Count < size - (ids.ContainsKey(blank) ? 0 : 1)) throw Invalid();
        string? pad = Value(options, "pad_token") ?? Value(decoder, "pad_token");
        if (pad != null && symbols.TryGetValue(pad, out int index) && index != blank) throw Invalid();
        return new(ids, options, decoder);

        void Assign(TokenizerSymbol symbol)
        {
            if (symbol.Index < 0 || symbol.Content.Length == 0) throw Invalid();
            // Front-end-only instructions may extend past the CTC projection and are never emitted.
            if (symbol.Index >= size) return;
            if (symbols.TryGetValue(symbol.Content, out int current) && current != symbol.Index ||
                ids.TryGetValue(symbol.Index, out var previous) && previous != symbol.Content) throw Invalid();
            symbols[symbol.Content] = symbol.Index;
            ids[symbol.Index] = symbol.Content;
        }
    }

    public string Decode(IReadOnlyList<long> transcript)
    {
        var result = new StringBuilder();
        foreach (long id in transcript)
        {
            if (!_tokens.TryGetValue(checked((int)id), out string? symbol)) throw Invalid();
            if (symbol == _delimiter) result.Append(_replacement);
            else if (symbol != _bos && symbol != _eos && symbol != "<pad>") result.Append(symbol);
        }
        var text = result.ToString().Trim();
        return _lowercase ? text.ToLowerInvariant() : text;
    }

    private static string? Value(JsonElement root, string key) => Property(root, key).ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.String => root.GetProperty(key).GetString(),
        JsonValueKind.Object => ReadSymbol(root.GetProperty(key), 0, true).Content,
        _ => throw Invalid()
    };

    private static InvalidDataException Invalid() => new(Missing);
}
