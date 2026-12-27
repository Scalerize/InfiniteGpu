using System.Text.Json.Serialization;

namespace InfiniteGPU.Compute.Operators;

/// <summary>A bounded, one-level integer relation between two declared symbolic dimensions.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DimensionRelation([property: JsonRequired] string Base, [property: JsonRequired] int Scale,
    [property: JsonRequired] int Offset)
{
    public long Apply(long size) => checked(Scale * size + Offset);

    public static bool Match(IReadOnlyDictionary<string, DimensionRelation>? expected,
        IReadOnlyDictionary<string, DimensionRelation>? actual) =>
        expected == null ? actual == null : actual != null && expected.Count == actual.Count &&
            expected.All(p => actual.TryGetValue(p.Key, out var item) && p.Value == item);

    public static void Validate(IReadOnlyDictionary<string, DimensionRelation>? relations,
        IReadOnlyDictionary<string, DimensionRange>? limits)
    {
        if (relations == null) return;
        if (limits == null || relations.Count is 0 or > 128 || relations.Count >= limits.Count) throw Invalid();
        foreach (var (name, rule) in relations)
        {
            if (rule is not { Base.Length: > 0 and <= 96, Scale: >= 1 and <= 65536, Offset: > int.MinValue } ||
                relations.ContainsKey(rule.Base) || !limits.TryGetValue(rule.Base, out var origin) ||
                !limits.TryGetValue(name, out var result) || !Valid(origin) || !Valid(result) ||
                rule.Apply(origin.Min) != result.Min || rule.Apply(origin.Max) != result.Max) throw Invalid();
        }

        static bool Valid(DimensionRange? range) =>
            range is { Min: >= 1, Max: <= int.MaxValue } && range.Min < range.Max;
        static InvalidDataException Invalid() => new("Invalid dimension relation or inconsistent bounds.");
    }

    /// <summary>A stage may receive just a derived port. Invert it exactly before checking its siblings.</summary>
    public static void Bind(IReadOnlyDictionary<string, DimensionRelation>? relations,
        IReadOnlyDictionary<string, DimensionRange>? limits, Dictionary<string, long> symbols)
    {
        if (relations == null) return;
        Validate(relations, limits);
        foreach (var (name, rule) in relations)
        {
            if (!symbols.TryGetValue(name, out long value)) continue;
            limits![name].Bind(value);
            long delta = checked(value - rule.Offset);
            long origin = Math.DivRem(delta, rule.Scale, out long remainder);
            if (remainder != 0 || !symbols.TryAdd(rule.Base, origin) && symbols[rule.Base] != origin)
                throw new ArgumentException("The input shapes do not satisfy the model's dimension relation.");
        }
        foreach (var (name, rule) in relations)
        {
            if (!symbols.TryGetValue(rule.Base, out long size)) continue;
            limits![rule.Base].Bind(size);
            symbols[name] = rule.Apply(size);
        }
    }
}
