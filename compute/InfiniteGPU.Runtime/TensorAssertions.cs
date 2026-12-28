using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Validation-only contracts execute before a program is submitted.
/// A sparse validator inspects indices and value dimensions, never the values.</summary>
public static class TensorAssertions
{
    public static bool Handles(TensorProperty property) =>
        property is >= TensorProperty.CheckCompressedIndices and <= TensorProperty.SizeWithDependency;

    public static bool ReturnsDependency(TensorProperty property) =>
        property is >= TensorProperty.AssertWithDependency and <= TensorProperty.SizeWithDependency;

    public static bool NeedsData(TensorProperty property, string inputName) =>
        property is >= TensorProperty.CheckCompressedIndices and <= TensorProperty.CheckLinearStatus && inputName != "values";

    public static void CheckMetadata(TensorMetadata tensor, long[]? shape, long[]? strides, ScalarType? type)
    {
        if (tensor.IsCoo || tensor.Specification.IsAffineQuantized || tensor.Specification.VariableAxis != null ||
            shape != null && !tensor.Specification.Dimensions.AsSpan().SequenceEqual(shape) ||
            strides != null && !tensor.Strides.AsSpan().SequenceEqual(strides) ||
            type.HasValue && tensor.Specification.Type != type)
            throw new InvalidDataException("A tensor does not match the asserted metadata.");
    }

    public static void CheckDependency(TensorMetadata tensor)
    {
        if (tensor.Specification.Type != ScalarType.Float32 || tensor.IsCoo || tensor.Conjugated || tensor.Negative ||
            tensor.StorageOffset != 0 || tensor.Specification.VariableAxis != null ||
            !tensor.Read(TensorProperty.IsContiguous).Scalar.Boolean)
            throw new InvalidDataException("Expected a dense FP32 validation dependency.");
    }

    private static void ValidateLayout(TensorMetadata[] layouts, ReadOnlyMemory<byte>[] data, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (layouts.Length is 0 or > 3 || data.Length is 0 or > 2 || data.Length > layouts.Length || layouts.Length - data.Length > 1) throw Invalid();
        int remaining = TensorPredicates.MaximumInputBytes;
        for (int i = 0; i < layouts.Length; ++i)
        {
            var value = layouts[i];
            if (value.IsCoo || value.Specification.IsAffineQuantized || value.Specification.VariableAxis != null ||
                value.Conjugated || value.Negative || !value.Read(TensorProperty.IsContiguous).Scalar.Boolean)
                throw Invalid();
            if (i >= data.Length) continue;
            if (data[i].Length != value.Specification.Bytes || data[i].Length > remaining) throw Invalid();
            remaining -= data[i].Length;
        }
    }

    public static void CheckInfo(TensorMetadata[] layouts, ReadOnlyMemory<byte>[] data, bool matrix,
        CancellationToken token)
    {
        ValidateLayout(layouts, data, token);
        if (layouts.Length != 1 || layouts[0].Specification.Type != ScalarType.Int32 ||
            matrix && layouts[0].ElementCount != 1) throw Invalid();
        var status = MemoryMarshal.Cast<byte, int>(data[0].Span);
        for (int i = 0; i < status.Length; i += 4096)
        {
            token.ThrowIfCancellationRequested();
            if (status.Slice(i, Math.Min(4096, status.Length - i)).ContainsAnyExcept(0))
                throw new InvalidDataException("A linear algebra routine reported a nonzero status.");
        }
    }

    public static void CheckSparse(TensorMetadata[] layouts, ReadOnlyMemory<byte>[] data, SparseStorage storage,
        int rows, int columns, bool coalesced, int? indexCount, CancellationToken token)
    {
        ValidateLayout(layouts, data, token);
        if (indexCount != null && (storage is not (SparseStorage.Csr or SparseStorage.Csc) ||
            indexCount < 1 || layouts.Length != 2)) throw Invalid();
        var specs = Array.ConvertAll(layouts, x => x.Specification);
        if (indexCount is int count)
            specs = [.. specs, new(ScalarType.Float32, [count])];
        var op = new SparseMatrix(storage, SparseAction.Construct, rows, columns, coalesced);
        SparseMatrixKernel.ValidateIndices(op, specs, data, token);
    }

    private static InvalidDataException Invalid() =>
        new("Expected supported dense, contiguous CPU input to a tensor validator.");
}
