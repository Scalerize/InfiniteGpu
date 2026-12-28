using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Scalar predicates for bounded, local program specialization. An alignment
/// check only needs the shape of the data tensor and the contents of the mask.</summary>
public static class TensorPredicates
{
    public const int MaximumInputBytes = 1 << 20;
    public const int MaximumExaminedBytes = 8 * MaximumInputBytes;

    public static bool ProjectsScalars(TensorProperty property) =>
        property is TensorProperty.IntegerList or TensorProperty.QuantizationParameters;

    public static TensorPropertyValue Project(TensorProperty property, TensorMetadata source,
        ReadOnlySpan<byte> payload, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var type = source.Specification;
        if (source.IsCoo || source.Negative || source.Conjugated || type.VariableAxis != null ||
            payload.Length > MaximumInputBytes || payload.Length != type.Bytes ||
            !source.Read(TensorProperty.IsContiguous).Scalar.Boolean) throw Invalid();
        if (property == TensorProperty.IntegerList && type.Type == ScalarType.Int32 && type.Dimensions is [> 0 and <= 32])
        {
            var input = MemoryMarshal.Cast<byte, int>(payload);
            var items = System.Collections.Immutable.ImmutableArray.CreateBuilder<long>(input.Length);
            foreach (int i in input) items.Add(i);
            return new(items.MoveToImmutable());
        }
        if (property == TensorProperty.QuantizationParameters && type.Type == ScalarType.Float32)
            return new(AffineParameters.Dynamic(MemoryMarshal.Cast<byte, float>(payload), false, token));
        throw Invalid();
    }

    public static bool Handles(TensorProperty property) =>
        property is TensorProperty.AllEqual or TensorProperty.AllClose or TensorProperty.LeftAligned;

    public static TensorPropertyValue Evaluate(TensorProperty property,
        TensorMetadata left, ReadOnlySpan<byte> x, TensorMetadata right, ReadOnlySpan<byte> y,
        CancellationToken token, SpecialArithmetic? settings = null)
    {
        token.ThrowIfCancellationRequested();
        var a = left.Specification;
        var b = right.Specification;
        if (!Handles(property) || (settings != null &&
            (settings.Kind != OperationKind.IsClose || property != TensorProperty.AllClose)) ||
            left.IsCoo || right.IsCoo || a.IsAffineQuantized || b.IsAffineQuantized ||
            a.VariableAxis != null || b.VariableAxis != null || y.Length != b.Bytes ||
            x.Length > MaximumInputBytes - y.Length ||
            !right.Read(TensorProperty.IsContiguous).Scalar.Boolean || right.Conjugated || right.Negative)
            throw Invalid();

        if (property == TensorProperty.LeftAligned)
        {
            if (!x.IsEmpty || a.Dimensions.Length != 3 || b.Type != ScalarType.Bool ||
                !a.Dimensions.AsSpan()[..2].SequenceEqual(b.Dimensions.AsSpan())) throw Invalid();
            int width = (int)b.Dimensions[1];
            bool aligned = true;
            for (int i = 0; i < y.Length; i += width)
                aligned &= RaggedKernel.PrefixLength(y.Slice(i, width), token) >= 0;
            return new(aligned);
        }
        if (x.Length != a.Bytes || a.Type != b.Type || !left.Read(TensorProperty.IsContiguous).Scalar.Boolean ||
            left.Conjugated || left.Negative) throw Invalid();
        if (property == TensorProperty.AllEqual)
        {
            if (!a.Matches(b)) return new(false);
            if (a.Type is ScalarType.Int8 or ScalarType.UInt8 or ScalarType.Int32 or ScalarType.Int64 or ScalarType.Bool)
            {
                if (a.Type == ScalarType.Bool && (x.ContainsAnyExcept((byte)0, (byte)1) ||
                    y.ContainsAnyExcept((byte)0, (byte)1))) throw Invalid();
                return new(x.SequenceEqual(y));
            }
            if (a.Type is not (ScalarType.Float32 or ScalarType.Complex64)) throw Invalid();
        }
        else
        {
            if (!a.Matches(b) || a.Type != ScalarType.Float32) throw Invalid();
            settings ??= new(OperationKind.IsClose);
        }

        // IEEE equality admits opposite signs of zero but excludes NaN.
        var first = MemoryMarshal.Cast<byte, float>(x);
        var second = MemoryMarshal.Cast<byte, float>(y);
        for (int i = 0; i < first.Length; ++i)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            if (settings == null ? first[i] != second[i] : !ManagedArithmetic.Close(first[i], second[i], settings))
                return new(false);
        }
        return new(true);
    }

    private static NotSupportedException Invalid() =>
        new("Unsupported tensor predicate inputs or inspection budget exceeded.");
}
