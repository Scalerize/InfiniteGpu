using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace InfiniteGPU.Backend.Features.Pricing.Application;

internal static class MaximumCostIdentity
{
    // Decimal JSON preserves trailing zeros. Normalize spending ceilings only.
    internal static decimal? Normalize(decimal? amount) => amount is decimal value
        ? decimal.Parse(value.ToString("G29", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture)
        : null;

    // Direct submissions in production retain their original JSON digest, including
    // decimal scale. On a mismatch, vary only the exact numeric field in the typed,
    // serialized request. Never rewrite a price-like substring in a prompt or tensor.
    internal static bool MatchesOtherScale(string? stored, ReadOnlySpan<byte> body, ReadOnlySpan<byte> name,
        ReadOnlySpan<byte> parent = default)
    {
        if (stored is not { Length: 64 }) return false;
        var reader = new Utf8JsonReader(body);
        if (!reader.Read() || !parent.IsEmpty && !Find(ref reader, parent) || !Find(ref reader, name) ||
            reader.TokenType != JsonTokenType.Number || !reader.TryGetDecimal(out var original) ||
            Normalize(original) is not decimal amount) return false;

        // A decimal has at most 28 fractional digits. Starting at the shortest
        // exact representation guarantees that fixed point formatting never rounds.
        using var prefix = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        prefix.AppendData(body[..(int)reader.TokenStartIndex]);
        var tail = body[(int)reader.BytesConsumed..];
        Span<byte> digits = stackalloc byte[64];
        for (int scale = amount.Scale; scale <= 28; ++scale)
        {
            if (scale == original.Scale) continue;
            if (!amount.TryFormat(digits, out int length, $"F{scale}", CultureInfo.InvariantCulture)) return false;
            using var candidate = prefix.Clone();
            candidate.AppendData(digits[..length]);
            candidate.AppendData(tail);
            if (Convert.ToHexString(candidate.GetHashAndReset()) == stored) return true;
        }
        return false;
    }

    private static bool Find(ref Utf8JsonReader reader, ReadOnlySpan<byte> name)
    {
        if (reader.TokenType != JsonTokenType.StartObject) return false;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            bool match = reader.ValueTextEquals(name);
            if (!reader.Read()) return false;
            if (match) return true;
            reader.Skip();
        }
        return false;
    }
}
