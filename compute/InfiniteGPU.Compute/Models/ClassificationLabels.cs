using System.Globalization;
using System.Text.Json;

namespace InfiniteGPU.Compute.Models;

/// <summary>A classifier shape gives a class count, never the meaning or order of those classes.
/// Read both directions of the declared dictionary. Conflicting or duplicate roles cannot authorize NLI.</summary>
public sealed class ClassificationLabels
{
    private ClassificationLabels(Dictionary<int, string> names, (int Positive, int Negative)? pair, bool inverse)
        => (Names, Inference, NeedsInverse) = (names, pair, inverse);

    internal IReadOnlyDictionary<int, string> Names { get; }
    public (int Positive, int Negative)? Inference { get; }
    internal bool NeedsInverse { get; }

    internal static ClassificationLabels Read(JsonElement config, int count)
    {
        Dictionary<int, string>? names = null;
        if (config.TryGetProperty("id2label", out var map) && map.ValueKind != JsonValueKind.Null)
        {
            if (map.ValueKind != JsonValueKind.Object) throw Malformed();
            names = [];
            foreach (var item in map.EnumerateObject())
            {
                if (!int.TryParse(item.Name, NumberStyles.None, CultureInfo.InvariantCulture, out int id) ||
                    (uint)id >= count || item.Value.ValueKind != JsonValueKind.String || !names.TryAdd(id, item.Value.GetString()!))
                    throw Malformed();
            }
        }
        Dictionary<string, int>? ids = null;
        if (config.TryGetProperty("label2id", out var inverse) && inverse.ValueKind != JsonValueKind.Null)
        {
            if (inverse.ValueKind != JsonValueKind.Object) throw Malformed();
            ids = new(StringComparer.Ordinal);
            foreach (var item in inverse.EnumerateObject())
                if (item.Value.ValueKind != JsonValueKind.Number || !item.Value.TryGetInt32(out int id) ||
                    (uint)id >= count || !ids.TryAdd(item.Name, id)) throw Malformed();
        }
        return Resolve(count, names, ids);
    }

    public static ClassificationLabels Resolve(int count, IReadOnlyDictionary<int, string>? names,
        IReadOnlyDictionary<string, int>? ids)
    {
        if (count < 1) throw Malformed();
        var result = new Dictionary<int, string>();
        if (names != null)
            foreach (var (id, name) in names)
            {
                if ((uint)id >= count || name == null) throw Malformed();
                result.Add(id, name);
            }
        var original = Roles(result);
        bool conflict = false;
        if (ids != null)
            foreach (var (name, id) in ids)
            {
                if ((uint)id >= count) throw Malformed();
                if (!result.TryAdd(id, name) && !string.Equals(result[id], name, StringComparison.OrdinalIgnoreCase))
                    conflict = true;
            }
        var pair = conflict ? null : Roles(result);
        return new(result, pair, pair != null && pair != original);

        (int Positive, int Negative)? Roles(Dictionary<int, string> labels)
        {
            int positive = -1, negative = -1;
            foreach (var (id, name) in labels)
            {
                if (Is(name, "entailment", "entail", "entails"))
                {
                    if (positive >= 0) return null;
                    positive = id;
                }
                else if (Is(name, "contradiction", "contradict", "contradicts"))
                {
                    if (negative >= 0) return null;
                    negative = id;
                }
            }
            if (positive < 0 || count < 2) return null;
            if (negative < 0 && count == 2) negative = 1 - positive;
            return negative < 0 ? null : (positive, negative);
        }

        static bool Is(string name, string first, string second, string third) =>
            name.Equals(first, StringComparison.OrdinalIgnoreCase) || name.Equals(second, StringComparison.OrdinalIgnoreCase) ||
            name.Equals(third, StringComparison.OrdinalIgnoreCase);
    }

    private static NotSupportedException Malformed() => new(TensorProgram.Incomplete);
}
