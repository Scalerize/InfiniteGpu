using System.Buffers.Binary;
using System.Numerics;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Local observations made before specializing a graph for an ordinary CPU tensor.
/// A missing field cannot be guessed from a layout, shape, or sequence of zero values.</summary>
public readonly record struct TensorStatus(
    bool? Pinned = null, bool? Leaf = null, bool? Inference = null,
    bool? ZeroTensor = null, long? OutputNumber = null, long? Version = null, bool? RetainsGradient = null,
    bool? RequiresGradient = null);

public sealed partial class TensorMetadata
{
    // These are optional observations local to one invocation. Storage groups
    // are relative ordinals within the arguments, never process addresses.
    public int? StorageGroup { get; }
    public long? StorageElements { get; }
    public bool? Coalesced { get; private init; }
    public bool Negative { get; }
    public ScalarValue? Element { get; }
    public TensorStatus? Status { get; init; }

    public static bool ReadsElement(TensorProperty property) => property is TensorProperty.Item or
        TensorProperty.AsBoolean or TensorProperty.AsFloat or TensorProperty.AsInteger or
        TensorProperty.ImplicitComplex or TensorProperty.ImplicitFloat or TensorProperty.ImplicitInteger or
        TensorProperty.ImplicitScalar or TensorProperty.ComplexParts or TensorProperty.ComplexReal or TensorProperty.ComplexImaginary;

    private long InternalOverlap()
    {
        if (NonOverlappingAndDense()) return 0;
        for (int i = 0; i < Strides.Length; i++)
            if (Strides[i] == 0 && Specification.Dimensions[i] > 1) return 1;
        return 2; // The pinned implementation conservatively reports "too hard".
    }

    private ScalarValue Decode(ReadOnlySpan<byte> payload)
    {
        if (ElementCount != 1 || Specification.IsAffineQuantized || Specification.VariableAxis != null ||
            payload.Length != Specification.Bytes || Conjugated || Negative)
            throw InvalidElement();
        return Specification.Type switch
        {
            ScalarType.Float32 => new((double)BinaryPrimitives.ReadSingleLittleEndian(payload)),
            ScalarType.Float64 => new(BinaryPrimitives.ReadDoubleLittleEndian(payload)),
            ScalarType.Complex64 => new(new Complex(BinaryPrimitives.ReadSingleLittleEndian(payload),
                BinaryPrimitives.ReadSingleLittleEndian(payload[4..]))),
            ScalarType.Int64 => new(BinaryPrimitives.ReadInt64LittleEndian(payload)),
            ScalarType.Int32 => new((long)BinaryPrimitives.ReadInt32LittleEndian(payload)),
            ScalarType.Int8 => new((long)unchecked((sbyte)payload[0])),
            ScalarType.UInt8 => new((long)payload[0]),
            ScalarType.Bool when payload[0] <= 1 => new(payload[0] != 0),
            _ => throw InvalidElement()
        };
    }

    private ScalarValue ConvertElement(TensorProperty property, TensorMetadata? other, ScalarValue? part)
    {
        if (property is TensorProperty.ImplicitComplex or TensorProperty.ImplicitFloat or
            TensorProperty.ImplicitInteger or TensorProperty.ImplicitScalar && !Specification.Dimensions.IsEmpty)
            throw InvalidElement();
        var value = Element ?? throw InvalidElement();
        return property switch
        {
            TensorProperty.ImplicitScalar or TensorProperty.Item => value,
            TensorProperty.AsBoolean => new(value.Number != Complex.Zero),
            TensorProperty.AsFloat or TensorProperty.ImplicitFloat => new(Real(value)),
            TensorProperty.AsInteger or TensorProperty.ImplicitInteger when value.Type == ScalarType.Int64 => value,
            TensorProperty.AsInteger when Real(value) is >= long.MinValue and < 9223372036854775808d =>
                new(checked((long)Real(value))),
            TensorProperty.ImplicitComplex => new(value.Number),
            TensorProperty.ComplexParts => new(new Complex(Real(value), Real(other?.Element ?? throw InvalidElement()))),
            TensorProperty.ComplexReal => new(new Complex(Real(value), Real(part!.Value))),
            TensorProperty.ComplexImaginary => new(new Complex(Real(part!.Value), Real(value))),
            _ => throw InvalidElement()
        };

        static double Real(ScalarValue x) => x.Type == ScalarType.Complex128 ? throw InvalidElement() : x.Real;
    }

    private static NotSupportedException InvalidElement() =>
        new("Expected a single tensor element representable in the requested scalar type.");
}
