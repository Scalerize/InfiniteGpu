using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal sealed partial record LibraryCall
{
    internal Dictionary<string, DimensionRange>? Limits() =>
        Dimensions?.ToDictionary(p => p.Key, p => new DimensionRange(p.Value.Min, p.Value.Max), StringComparer.Ordinal);

    private void CheckStructure()
    {
        if (Relations != null)
        {
            DimensionRelation.Validate(Relations, Limits());
            foreach (var (name, rule) in Relations)
            {
                var origin = Dimensions![rule.Base];
                if (Dimensions[name].Example is { } example &&
                    example != rule.Apply(origin.Example ?? Math.Max(2, origin.Min))) throw Invalid();
            }
        }
        if (InputTree is not { } tree) return;
        var available = Inputs.Select(i => i.Name).ToHashSet(StringComparer.Ordinal);
        int remaining = 256;
        if (Positional)
        {
            foreach (var child in Sequence(tree)) Visit(child, 1);
        }
        else
        {
            foreach (var pair in Map(tree))
            {
                if (Constants?.ContainsKey(pair.Name) == true) throw Invalid();
                Visit(pair.Value, 1, pair.Name == "past_key_values");
            }
        }
        if (available.Count > 0) throw Invalid();

        void Visit(JsonElement value, int depth, bool state = false)
        {
            if (--remaining < 0 || depth > 8) throw Invalid();
            if (value.ValueKind == JsonValueKind.String)
            {
                if (!available.Remove(value.GetString()!)) throw Invalid();
                return;
            }

            var members = Map(value);
            if (members.Length != 1) throw Invalid();
            var node = members[0];
            switch (node.Name)
            {
                case "dict":
                    foreach (var child in Map(node.Value)) Visit(child.Value, depth + 1);
                    break;
                case "tuple" or "list":
                    foreach (var child in Sequence(node.Value)) Visit(child, depth + 1);
                    break;
                case "cache" when state:
                    foreach (var child in CacheLeaves(tree, node.Value)) Visit(child, depth + 1);
                    break;
                default: throw Invalid();
            }
        }
    }

    private static JsonProperty[] Map(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Invalid();
        var pairs = value.EnumerateObject().ToArray();
        if (pairs.Length is < 1 or > 256 || pairs.Any(p => !Identifier(p.Name)) ||
            pairs.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != pairs.Length) throw Invalid();
        return pairs;
    }

    private static JsonElement.ArrayEnumerator Sequence(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() is < 1 or > 256) throw Invalid();
        return value.EnumerateArray();
    }
}
