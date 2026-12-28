using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Compute.Models;

/// <summary>Expected physical storage, supplied by the validated architecture.</summary>
public interface IStorageShape
{
    string Name { get; }
    long[] Dimensions { get; }
    string? StorageType { get; }
    long StorageBytes(int fallbackWidth);
}

public sealed record WeightSlice(string Name, string File, long Offset, long Length, string DType, long[] Dimensions)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public GgmlType? Ggml { get; internal init; }

    // Present only in a provider's remote manifest. Staged weights are always in native tensor order.
    [System.Text.Json.Serialization.JsonInclude]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    internal TensorSource? SourceLayout { get; init; }

    // Quantization overrides use the original joined name before logical projection.
    internal string? PackingModule { get; init; }

    // A stored ZIP record can be coalesced with the preceding payload only across container metadata.
    internal long PreviousPayloadEnd { get; init; } = -1;

    internal void ValidateExtent(long sourceBytes) =>
        new StorageView(Name, Offset, Length).Validate(Element(DType), Dimensions, sourceBytes);

    private static ScalarType Element(string dtype) => dtype switch
    {
        "F32" => ScalarType.Float32, "F64" => ScalarType.Float64,
        "F16" => ScalarType.Float16, "BF16" => ScalarType.BFloat16,
        "U8" => ScalarType.UInt8, "I8" => ScalarType.Int8, "BOOL" => ScalarType.Bool,
        "U16" => ScalarType.UInt16, "I16" => ScalarType.Int16,
        "U32" => ScalarType.UInt32, "I32" => ScalarType.Int32,
        "U64" => ScalarType.UInt64, "I64" => ScalarType.Int64,
        "F8_E4M3" => ScalarType.Float8E4M3FN, "F8_E5M2" => ScalarType.Float8E5M2,
        "F8_E8M0" => ScalarType.Float8E8M0, "C64" => ScalarType.Complex64,
        _ => throw new InvalidDataException("Invalid checkpoint element type.")
    };

    public void Validate(IStorageShape shape)
    {
        if (shape.Name != Name || !shape.Dimensions.AsSpan().SequenceEqual(Dimensions) ||
            (shape.StorageType != null ? DType != shape.StorageType : DType is not ("F32" or "F16" or "BF16")) ||
            shape.StorageBytes(DType == "F32" ? 4 : 2) != Length)
            throw new InvalidDataException($"Missing or incompatible model tensor {shape.Name}.");
    }
}

public interface IWeights
{
    WeightSlice Resolve(string name);
}
