using System.Collections.Immutable;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Logical dimensions and physical strides are independent, including for unit axes.
/// Only real, unmodified tensor storage representable by TensorSpec is accepted.</summary>
public sealed partial class TensorMetadata
{
    public TensorSpec Specification { get; }
    public ImmutableArray<long> Strides { get; }
    public long StorageOffset { get; }
    public long ElementCount { get; }
    public bool Conjugated { get; }
    public AffineParameters? Quantization { get; }
    public int SparseAxes { get; }
    public long StoredEntries { get; }
    public bool IsCoo => SparseAxes != 0 && CompressedLayout == null;

    // A coordinate tensor has no strided view. Count the stored slots, including
    // duplicate coordinates and explicit zeroes, without reading either buffer.
    public static TensorMetadata Coordinate(TensorSpec specification, ReadOnlySpan<long> indices,
        ReadOnlySpan<long> values, bool? coalesced = null)
    {
        ArgumentNullException.ThrowIfNull(specification);
        var shape = specification.Dimensions.AsSpan();
        if (specification.Type != ScalarType.Float32 || specification.VariableAxis != null ||
            shape.Length > 8 || indices.Length != 2 || indices[0] < 1 || indices[0] > shape.Length ||
            indices[1] < 0 || indices[1] > int.MaxValue || values.IsEmpty || values[0] != indices[1] ||
            !values[1..].SequenceEqual(shape[(int)indices[0]..]))
            throw new InvalidDataException("Incompatible coordinate and value dimensions.");
        return new(specification, (int)indices[0], indices[1]) { Coalesced = coalesced };
    }

    private TensorMetadata(TensorSpec specification, int sparseAxes, long entries)
    {
        Specification = specification;
        SparseAxes = sparseAxes;
        StoredEntries = entries;
        ElementCount = specification.Bytes / sizeof(float);
        Strides = [];
    }

    public TensorMetadata(TensorSpec specification, ReadOnlySpan<long> strides, long storageOffset)
        : this(specification, strides, storageOffset, false, null) { }

    public TensorMetadata(TensorSpec specification, ReadOnlySpan<long> strides, long storageOffset,
        bool conjugated, AffineParameters? quantization, bool negative = false,
        ReadOnlySpan<byte> element = default, int? storageGroup = null, long? storageBytes = null)
    {
        ArgumentNullException.ThrowIfNull(specification);
        if (conjugated && specification.Type != ScalarType.Complex64 ||
            quantization.HasValue != (specification.IsAffineQuantized && specification.ChannelAxis == null) ||
            quantization is { } q && (q.Scale <= 0 || q.Signed != (specification.Type == ScalarType.Int8)))
            throw new InvalidDataException("Tensor metadata does not match the storage type.");
        Quantization = quantization;
        Conjugated = conjugated;
        if (storageOffset < 0 || strides.Length != specification.Dimensions.Length)
            throw new InvalidDataException("Invalid tensor storage layout.");
        long elements = 1, last = storageOffset;
        for (int i = 0; i < strides.Length; i++)
        {
            if (strides[i] < 0) throw new InvalidDataException("Negative tensor stride.");
            elements = checked(elements * specification.Dimensions[i]);
            last = checked(last + (specification.Dimensions[i] - 1) * strides[i]);
        }
        Specification = specification;
        Strides = [.. strides];
        StorageOffset = storageOffset;
        ElementCount = elements;
        Negative = negative;
        if (!element.IsEmpty) Element = Decode(element);
        if (storageBytes.HasValue || storageGroup.HasValue)
        {
            long unit = (specification.Bytes - specification.ParameterBytes) / elements;
            if (storageGroup is not >= 0 || storageBytes is not > 0 ||
                storageBytes.Value % unit != 0 || last >= storageBytes.Value / unit)
                throw new InvalidDataException("A tensor exceeds its storage.");
            StorageGroup = storageGroup;
            StorageElements = storageBytes.Value / unit;
        }
    }

    public TensorPropertyValue Read(TensorProperty property, long? axis = null,
        TensorOrder order = TensorOrder.RowMajor, TensorMetadata? other = null, ScalarValue? part = null)
    {
        var shape = Specification.Dimensions;
        if ((property is TensorProperty.Dimension or TensorProperty.Stride) != axis.HasValue ||
            (property is TensorProperty.SameShape or TensorProperty.SameStorageView or TensorProperty.SameStorageElements or
                TensorProperty.ShallowCopy or TensorProperty.ComplexParts) != (other != null) ||
            (property is TensorProperty.ComplexReal or TensorProperty.ComplexImaginary) != part.HasValue ||
            order != TensorOrder.RowMajor && property is not (TensorProperty.IsContiguous or TensorProperty.MatchesStrides))
            throw new InvalidDataException("Incorrect tensor property operands.");
        if (CompressedLayout != null && !ReadsAllocationMetadata(property))
            throw new NotSupportedException("Uninitialized sparse storage has no readable values or indices.");
        if (IsCoo && property is not (TensorProperty.SparseAxes or TensorProperty.DenseAxes or
            TensorProperty.CooSparseAxes or TensorProperty.CooDenseAxes or TensorProperty.StoredEntries or
            TensorProperty.Dimension or TensorProperty.Dimensions or TensorProperty.Rank or
            TensorProperty.ElementCount or TensorProperty.ElementSize or TensorProperty.Coalesced or TensorProperty.ShallowCopy))
            throw new NotSupportedException("A coordinate descriptor has no strided view.");
        int index = 0;
        if (axis is long d)
        {
            if (d < -shape.Length || d >= shape.Length) throw new InvalidDataException("Tensor axis is out of range.");
            index = (int)(d < 0 ? d + shape.Length : d);
        }

        return property switch
        {
            TensorProperty.Rank => new((long)shape.Length),
            // Only status snapshots of exact, local, strided CPU tensors can enter these branches.
            TensorProperty.DeviceIndex when Status.HasValue => new(-1L),
            TensorProperty.CudnnAcceptable or TensorProperty.Distributed when Status.HasValue => new(false),
            TensorProperty.Pinned when Status?.Pinned is bool pinned => new(pinned),
            TensorProperty.RetainsGradient when Status?.RetainsGradient is bool retains => new(retains),
            TensorProperty.Leaf when Status?.Leaf is bool leaf => new(leaf),
            TensorProperty.Inference when Status?.Inference is bool inference => new(inference),
            TensorProperty.ZeroTensor when Status?.ZeroTensor is bool zero => new(zero),
            TensorProperty.OutputNumber when Status?.OutputNumber is long number and >= 0 and <= uint.MaxValue => new(number),
            TensorProperty.Version when Status is { Inference: false, Version: long version and >= 0 and <= uint.MaxValue } => new(version),
            TensorProperty.Dimensions => new(shape),
            TensorProperty.Dimension => new(shape[index]),
            TensorProperty.Strides => new(Strides),
            TensorProperty.Stride => new(Strides[index]),
            TensorProperty.StorageOffset => new(StorageOffset),
            TensorProperty.ElementCount => new(ElementCount),
            TensorProperty.ElementSize => new((Specification.Bytes - Specification.ParameterBytes) / ElementCount),
            TensorProperty.SparseAxes => new((long)SparseAxes),
            TensorProperty.DenseAxes => new((long)(shape.Length - SparseAxes)),
            TensorProperty.CooSparseAxes when IsCoo => new((long)SparseAxes),
            TensorProperty.CooDenseAxes when IsCoo => new((long)(shape.Length - SparseAxes)),
            TensorProperty.StoredEntries when IsCoo || CompressedLayout != null => new(StoredEntries),
            TensorProperty.NonOverlappingAndDense => new(NonOverlappingAndDense()),
            TensorProperty.InternalOverlap => new(InternalOverlap()),
            TensorProperty.NegativeView => new(Negative),
            TensorProperty.Coalesced when Coalesced is bool flag => new(flag),
            TensorProperty.ShallowCopy when !Specification.IsAffineQuantized && !other!.Specification.IsAffineQuantized =>
                new(IsCoo == other.IsCoo),
            TensorProperty.SameStorageView when StorageGroup.HasValue && other!.StorageGroup.HasValue =>
                new(StorageGroup == other.StorageGroup && StorageOffset == other.StorageOffset &&
                    shape.AsSpan().SequenceEqual(other.Specification.Dimensions.AsSpan()) &&
                    Strides.AsSpan().SequenceEqual(other.Strides.AsSpan())),
            TensorProperty.SameStorageElements when StorageElements.HasValue && other!.StorageElements.HasValue =>
                new(StorageElements == other.StorageElements),
            _ when ReadsElement(property) => new(ConvertElement(property, other, part)),
            TensorProperty.MatchesStrides => new(Contiguous(order, checkStrideOrder: true)),
            TensorProperty.FirstDimension when !shape.IsEmpty => new(shape[0]),
            TensorProperty.IsContiguous => new(Contiguous(order)),
            TensorProperty.IsSigned when !Specification.IsAffineQuantized => new(Specification.Type is ScalarType.Int8 or ScalarType.Int32 or
                ScalarType.Int64 or ScalarType.Float32 or ScalarType.Float64 or ScalarType.Complex64),
            TensorProperty.IsFloatingPoint => new(Specification.Type is ScalarType.Float32 or ScalarType.Float64),
            TensorProperty.IsComplex => new(Specification.Type == ScalarType.Complex64),
            TensorProperty.IsConjugated => new(Conjugated),
            TensorProperty.QuantizationScale when Quantization is { } scale => new(scale.Scale),
            TensorProperty.QuantizationZeroPoint when Quantization is { } zero => new((long)zero.ZeroPoint),
            TensorProperty.ChannelAxis when Specification.ChannelAxis is int channel => new((long)channel),
            TensorProperty.QuantizationScheme when Specification.IsAffineQuantized =>
                new(Specification.ChannelAxis is null ? AffineScheme.PerTensor : AffineScheme.PerChannel),
            TensorProperty.SameShape => new(shape.AsSpan().SequenceEqual(other!.Specification.Dimensions.AsSpan())),
            _ => throw new NotSupportedException("Unsupported tensor property.")
        };
    }

    private bool NonOverlappingAndDense()
    {
        // Unit dimensions do not constrain the layout. Order the others by
        // stride and verify the exact extent, allowing transposed storage.
        Span<int> axes = stackalloc int[Strides.Length];
        int count = 0;
        for (int i = 0; i < Strides.Length; i++)
        {
            if (Specification.Dimensions[i] == 1) continue;
            int j = count++;
            while (j > 0 && Strides[axes[j - 1]] > Strides[i])
            {
                axes[j] = axes[j - 1];
                j--;
            }
            axes[j] = i;
        }
        long extent = 1;
        foreach (int i in axes[..count])
        {
            if (Strides[i] != extent) return false;
            extent *= Specification.Dimensions[i];
        }
        return true;
    }

    private bool Contiguous(TensorOrder order, bool checkStrideOrder = false)
    {
        int rank = Strides.Length;
        if (order == TensorOrder.ChannelsLast2D && rank != 4 ||
            order == TensorOrder.ChannelsLast3D && rank != 5) return false;
        if (!Enum.IsDefined(order)) throw new InvalidDataException("Unknown tensor order.");
        if (checkStrideOrder && (order == TensorOrder.RowMajor || Strides[1] == 0)) return false;
        Int128 minimum = 0;
        long stride = 1;
        for (int i = 0; i < rank; ++i)
        {
            // In channels-last storage C is innermost, then the spatial axes, then N.
            int axis = order == TensorOrder.RowMajor ? rank - 1 - i :
                i == 0 ? 1 : i == rank - 1 ? 0 : rank - i;
            long size = Specification.Dimensions[axis];
            if (checkStrideOrder)
            {
                // PyTorch distinguishes channels-last-like stride ordering
                // (which admits holes) from actual contiguous storage.
                if (Strides[axis] < minimum || axis == 0 && minimum == Strides[1]) return false;
                minimum = (Int128)Strides[axis] * size;
                continue;
            }
            if (size == 1) continue;
            if (Strides[axis] != stride) return false;
            stride *= size;
        }
        return true;
    }
}

public enum AffineScheme { PerTensor, PerChannel }

public readonly record struct TensorPropertyValue
{
    public ScalarValue Scalar { get; }
    public AffineScheme? Scheme { get; }
    public AffineParameters? Parameters { get; }
    internal TensorPropertyValue(AffineParameters parameters) => Parameters = parameters;
    internal TensorPropertyValue(AffineScheme scheme) => Scheme = scheme;
    internal TensorPropertyValue(ScalarValue scalar) => Scalar = scalar;
    public ImmutableArray<long> Vector { get; }
    public bool IsVector => !Vector.IsDefault;
    public TensorPropertyValue(long value) => Scalar = new(value);
    public TensorPropertyValue(double value) => Scalar = new(value);
    public TensorPropertyValue(bool value) => Scalar = new(value);
    public TensorPropertyValue(ImmutableArray<long> vector) =>
        Vector = !vector.IsDefault ? vector : throw new ArgumentException("Expected a complete vector.", nameof(vector));
}
