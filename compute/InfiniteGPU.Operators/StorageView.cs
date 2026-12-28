namespace InfiniteGPU.Compute.Operators;

/// <summary>Offsets and lengths are bytes, strides are elements. A view never owns or opens its source.</summary>
public sealed record StorageView(string Source, long Offset, long Length, long[]? Strides = null,
    string? Quantization = null, string? Scale = null)
{
    public long Validate(ScalarType element, ReadOnlySpan<long> dimensions, long sourceBytes)
    {
        if (string.IsNullOrWhiteSpace(Source) || sourceBytes < 0 || Offset < 0 || Length < 0 ||
            Offset > sourceBytes - Length || dimensions.Length > 64 ||
            Strides != null && dimensions.Length != Strides.Length ||
            Scale != null && string.IsNullOrWhiteSpace(Quantization))
            throw Invalid();

        try
        {
            long count = 1;
            bool empty = dimensions.Contains(0L);
            for (int i = 0; i < dimensions.Length; i++)
            {
                if (dimensions[i] < 0 || Strides?[i] < 0) throw Invalid();
                if (!empty) count = checked(count * dimensions[i]);
            }
            if (empty) count = 0;
            long bytes = Size(element, count);
            if (Strides == null || empty)
            {
                if (bytes != Length) throw Invalid();
                return bytes;
            }

            // Permit transposes and sliced views but never overlapping writable aliases.
            Span<long> stride = stackalloc long[dimensions.Length];
            Span<long> extent = stackalloc long[dimensions.Length];
            Strides.CopyTo(stride);
            dimensions.CopyTo(extent);
            stride.Sort(extent);
            long span = 1;
            for (int i = 0; i < extent.Length; ++i)
            {
                if (extent[i] == 1) continue;
                if (stride[i] < span) throw Invalid();
                span = checked(span + (extent[i] - 1) * stride[i]);
            }
            if (Size(element, span) != Length) throw Invalid();
            return bytes;
        }
        catch (OverflowException)
        {
            throw Invalid();
        }
    }

    private static long Size(ScalarType element, long count) => element switch
    {
        ScalarType.Int2 or ScalarType.UInt2 => count / 4 + (count % 4 == 0 ? 0 : 1),
        ScalarType.Int4 or ScalarType.UInt4 or ScalarType.Float4E2M1 => count / 2 + count % 2,
        ScalarType.Bool or ScalarType.Int8 or ScalarType.UInt8 or ScalarType.Float8E4M3FN or
            ScalarType.Float8E4M3FNUZ or ScalarType.Float8E5M2 or ScalarType.Float8E5M2FNUZ or
            ScalarType.Float8E8M0 => count,
        ScalarType.Int16 or ScalarType.UInt16 or ScalarType.Float16 or ScalarType.BFloat16 => checked(2 * count),
        ScalarType.Int32 or ScalarType.UInt32 or ScalarType.Float32 => checked(4 * count),
        ScalarType.Int64 or ScalarType.UInt64 or ScalarType.Float64 or ScalarType.Complex64 => checked(8 * count),
        ScalarType.Complex128 => checked(16 * count),
        _ => throw Invalid()
    };

    private static InvalidDataException Invalid() => new("Invalid tensor storage range, layout or element type.");
}
