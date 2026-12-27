using System.Text.Json;
using System.Text.Json.Serialization;

namespace InfiniteGPU.Compute.Operators;

/// <summary>Scalar representations retain their portable ONNX wire identifier.</summary>
public enum ScalarType
{
    Unknown, Float32, UInt8, Int8, UInt16, Int16, Int32, Int64, String, Bool, Float16,
    Float64, UInt32, UInt64, Complex64, Complex128, BFloat16, Float8E4M3FN, Float8E4M3FNUZ,
    Float8E5M2, Float8E5M2FNUZ, UInt4, Int4, Float4E2M1, Float8E8M0, UInt2, Int2
}

[JsonConverter(typeof(AxisConverter))]
public readonly record struct Axis
{
    public long? Size { get; }
    public string? Symbol { get; }
    public Axis(long size)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(size);
        Size = size;
    }
    public Axis(string symbol)
    {
        if (string.IsNullOrWhiteSpace(symbol) || symbol.Length > 512 || symbol.Any(char.IsControl))
            throw new InvalidDataException("Invalid dimension name.");
        Symbol = symbol;
    }
}

public sealed class AxisConverter : JsonConverter<Axis>
{
    public override Axis Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType switch
        {
            JsonTokenType.Number when reader.TryGetInt64(out long size) && size >= 0 => new(size),
            JsonTokenType.String => new(reader.GetString()!),
            JsonTokenType.Null => default,
            _ => throw new JsonException("Invalid dimension.")
        };

    public override void Write(Utf8JsonWriter writer, Axis value, JsonSerializerOptions options)
    {
        if (value.Size is { } size) writer.WriteNumberValue(size);
        else if (value.Symbol is { } symbol) writer.WriteStringValue(symbol);
        else writer.WriteNullValue();
    }
}

public sealed record DimensionRange(long Min, long Max)
{
    public void Validate()
    {
        if (Min < 0 || Max < Min)
            throw new InvalidDataException("Invalid dimension range.");
    }

    public void Bind(long actual)
    {
        Validate();
        if (actual < Min || actual > Max)
            throw new ArgumentException($"This model expects a dimension between {Min} and {Max}.");
    }
}

public sealed record ValueShape(ScalarType Element, Axis[] Axes)
{
    public void Bind(ScalarType actual, ReadOnlySpan<long> sizes, IDictionary<string, long> symbols,
        IReadOnlyDictionary<string, DimensionRange>? limits = null)
    {
        if (Element != ScalarType.Unknown && actual != Element || Axes.Length != sizes.Length)
            throw new ArgumentException("Incompatible tensor type or rank.");
        for (int i = 0; i < sizes.Length; i++)
        {
            long size = sizes[i];
            if (size < 0 || Axes[i].Size is { } fixedSize && size != fixedSize)
                throw new ArgumentException("Incorrect tensor shape.");
            if (Axes[i].Symbol is not { } symbol) continue;
            if (limits != null && limits.TryGetValue(symbol, out var range)) range.Bind(size);
            if (!symbols.TryAdd(symbol, size) && symbols[symbol] != size)
                throw new ArgumentException("A symbolic dimension has conflicting sizes.");
        }
    }

    public static ScalarType Parse(string type) =>
        Enum.TryParse<ScalarType>(type, ignoreCase: true, out var value) && value != ScalarType.Unknown &&
        Enum.IsDefined(value) && string.Equals(value.ToString(), type, StringComparison.OrdinalIgnoreCase)
            ? value : throw new InvalidDataException("Unknown tensor element type.");
}
