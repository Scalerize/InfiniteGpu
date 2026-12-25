using System.Text.Json;

namespace InfiniteGPU.Compute.Planning;

/// <summary>Two per-frequency divisors for short and extended contexts. A deserialized
/// assignment compares by value with the original pinned configuration.</summary>
public sealed record RotaryFactors(double[] Short, double[] Long)
{
    internal static RotaryFactors Read(JsonElement root)
    {
        static double[] Parse(JsonElement settings, string key)
        {
            if (!settings.TryGetProperty(key, out var array) || array.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Missing rotary factors.");
            return array.EnumerateArray().Select(v => v.GetDouble()).ToArray();
        }
        return new(Parse(root, "short_factor"), Parse(root, "long_factor"));
    }

    internal void Validate()
    {
        static bool Invalid(double x) => !double.IsFinite(x) || !float.IsFinite((float)(1 / x)) || x <= 0;
        if (Short is not { Length: > 0 } || Long == null || Short.Length != Long.Length ||
            Array.Exists(Short, Invalid) || Array.Exists(Long, Invalid))
            throw new InvalidDataException("Invalid rotary factors.");
    }

    public bool Equals(RotaryFactors? other) => other != null && Short.AsSpan().SequenceEqual(other.Short) &&
        Long.AsSpan().SequenceEqual(other.Long);
    public override int GetHashCode() => HashCode.Combine(Short.Length, Long.Length);
}
