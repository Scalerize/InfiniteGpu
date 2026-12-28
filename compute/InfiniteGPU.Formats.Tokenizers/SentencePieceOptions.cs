using System.Text.Json;
using static InfiniteGPU.Compute.Models.SentencePieceModel;
using static InfiniteGPU.Compute.Models.TokenMetadata;

namespace InfiniteGPU.Compute.Models;

/// <summary>Overlay the explicit Hub ID assignments and boundary policy on the learned piece table.</summary>
internal sealed class SentencePieceOptions
{
    private readonly Dictionary<string, int> _indices = new(StringComparer.Ordinal);
    private readonly Dictionary<int, TokenizerSymbol> _assigned = [];
    private readonly int _base;
    private readonly int _limit;
    private int _next;

    private SentencePieceOptions(string[] tokens, int limit)
    {
        _base = _next = tokens.Length;
        _limit = limit;
        for (int i = 0; i < _base; ++i)
            if (!_indices.TryAdd(tokens[i], i)) throw Invalid();
    }

    internal static SentencePieceModel Apply(SentencePieceModel model, byte[]? config, byte[]? special,
        byte[]? added, int limit, CancellationToken ct)
    {
        using var settings = Parse(config);
        using var map = Parse(special);
        using var ids = Parse(added);
        var options = new SentencePieceOptions(model.Tokens, limit);
        var root = settings?.RootElement ?? default;

        Additions(root, ids, options.Assign, ct);

        // Sentinel ids follow the learned Unigram table in reverse order.
        if (Property(root, "extra_ids") is { ValueKind: JsonValueKind.Number } extra)
        {
            int count = Number(extra);
            if (count < 0 || count * 100L > limit) throw Invalid();
            for (int i = 0; i < count; ++i)
            {
                if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
                string label = FormattableString.Invariant($"<extra_id_{count - i - 1}>");
                options.Assign(new(checked(options._base + i), label, true));
            }
        }
        options.Specials(map?.RootElement ?? default);
        options.Specials(root);
        options.ValidateAssignments();
        int? begin = Boundary("bos_token", model.Beginning);
        int? end = Boundary("eos_token", model.End);
        var rules = model.Rules with
        {
            Prefix = Flag(root, "add_prefix_space", model.Rules.Prefix),
            FirstSegmentOnly = !model.Unigram && !model.Rules.Collapse && model.Rules.EscapeSpaces &&
                !Flag(root, "legacy", true)
        };
        return model with
        {
            Beginning = Enabled("add_bos_token", !model.Unigram && begin.HasValue, begin),
            End = Enabled("add_eos_token", model.Unigram && end.HasValue, end),
            Rules = rules,
            Added = options._assigned
        };

        int? Enabled(string name, bool fallback, int? id) =>
            Flag(root, name, fallback) ? id ?? throw Invalid() : null;

        int? Boundary(string name, int? id)
        {
            var value = Property(root, name);
            if (value.ValueKind == JsonValueKind.Undefined) value = Property(map?.RootElement ?? default, name);
            if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return id;
            return options._indices[ReadSymbol(value, 0, true).Content];
        }
    }

    private void Assign(TokenizerSymbol symbol)
    {
        if (symbol.Index < 0 || string.IsNullOrEmpty(symbol.Content) ||
            _indices.TryGetValue(symbol.Content, out int old) && old != symbol.Index ||
            symbol.Index < _base && !_indices.ContainsKey(symbol.Content) ||
            _assigned.TryGetValue(symbol.Index, out var previous) && previous.Content != symbol.Content ||
            100L * (_assigned.Count + 1) > _limit) throw Invalid();
        _assigned[symbol.Index] = symbol;
        _indices[symbol.Content] = symbol.Index;
        if (symbol.Index >= _next) _next = checked(symbol.Index + 1);
    }

    private void ValidateAssignments()
    {
        if (_next - _base > _assigned.Count) throw Invalid();
        for (int i = _base; i < _next; ++i)
            if (!_assigned.ContainsKey(i)) throw Invalid();
    }

    private void Specials(JsonElement map)
    {
        if (map.ValueKind != JsonValueKind.Object) return;
        foreach (var property in map.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.Null) continue;
            if (property.NameEquals("additional_special_tokens") && property.Value.ValueKind == JsonValueKind.Array)
                foreach (var value in property.Value.EnumerateArray()) Add(value);
            else if (property.Name is "bos_token" or "eos_token" or "unk_token" or "pad_token" or
                "sep_token" or "cls_token" or "mask_token") Add(property.Value);
        }

        void Add(JsonElement value)
        {
            var symbol = ReadSymbol(value, 0, true);
            int i = _indices.GetValueOrDefault(symbol.Content, _next);
            if (_assigned.TryGetValue(i, out var known) && known.Special) return;
            Assign(symbol with { Index = i });
        }
    }
}
