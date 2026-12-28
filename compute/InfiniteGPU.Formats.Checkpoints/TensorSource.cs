namespace InfiniteGPU.Compute.Models;

internal sealed record TensorPart(long Start, long Length);
internal sealed record TensorSource(bool Kernel, TensorPart[]? Parts, long PreviousEnd)
{
    // Keep the planner and the transfer path on the same sparse-read policy.
    internal const int SeparateRows = 32;
    internal const long SeparateGap = 1L << 20;
    // A compact column window skips the remainder of each source row. Keep
    // this as one descriptor even when the source has millions of rows.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public long Stride { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public long StrideRows { get; init; }

    // Unlike HDF5 chunks, these independent row bands can be requested
    // directly, without reading any of the other providers' projections.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Split { get; init; }

    internal long SpanBytes(WeightSlice tensor)
    {
        if (Stride == 0 && StrideRows == 0) return tensor.Length;
        long rows = StrideRows;
        if (tensor.Dimensions.Length is < 1 or > 3 || tensor.Length <= 0 || rows <= 1 ||
            tensor.Length % rows != 0) throw Invalid();
        long width = tensor.Length / rows;
        if (Stride <= width || Stride > (long.MaxValue - width) / (rows - 1))
            throw Invalid();
        return (rows - 1) * Stride + width;
    }

    internal static long End(WeightSlice tensor) => tensor.SourceLayout?.Parts is { Length: > 0 } parts
        ? checked(parts[^1].Start + parts[^1].Length)
        : checked(tensor.Offset + (tensor.SourceLayout?.SpanBytes(tensor) ?? tensor.Length));

    internal static void Validate(WeightSlice tensor, long bytes)
    {
        if (tensor.SourceLayout is not { } source || tensor.Offset < 1 || source.PreviousEnd is < -1 ||
            source.PreviousEnd > tensor.Offset || source.Parts is { } parts && parts.Any(part => part == null) ||
            tensor.Length != ByteLength(tensor.DType, tensor.Dimensions) || tensor.Dimensions.Length > 16 ||
            source.Kernel && tensor.Dimensions.Length < 2 || End(tensor) > bytes) throw Invalid();
        if (source.Split && (source.Kernel || source.Stride != 0 || source.Parts?.Length is not (3 or 4))) throw Invalid();
        if (source.Parts == null) return;
        if (source.Parts.Length == 0 || source.Parts[0].Start != tensor.Offset) throw Invalid();
        long next = tensor.Offset, remaining = source.SpanBytes(tensor);
        foreach (var part in source.Parts)
        {
            if (part.Start < next || part.Length < 1 || part.Length > remaining || part.Start > bytes - part.Length)
                throw Invalid();
            next = part.Start + part.Length;
            remaining -= part.Length;
        }
        if (remaining != 0) throw Invalid();
    }

    internal static InvalidDataException Invalid() => new("Invalid checkpoint tensor storage.");

    internal static WeightSlice Bind(WeightSlice tensor, string name, bool kernel, long previous)
    {
        var shape = tensor.Dimensions;
        // TensorFlow and Flax kernels are [spatial..., input, output]. Matrix products and convolutions
        // in the worker use [output, input, spatial...]. Embeddings already have the native order.
        if (kernel)
        {
            if (shape.Length < 2) throw Invalid();
            shape = [shape[^1], shape[^2], .. shape.AsSpan(0, shape.Length - 2)];
        }
        // Sparse HDF5 allocation may leave an arbitrary hole between adjacent datasets.
        // Amortize short metadata gaps but never stream a large unused hole to a worker.
        if (previous >= 0 && tensor.Offset - previous > CheckpointRanges.WindowBytes) previous = -1;
        return tensor with
        {
            Name = name, Dimensions = shape, PreviousPayloadEnd = previous,
            SourceLayout = new(kernel, tensor.SourceLayout?.Parts, previous)
        };
    }

    internal static long ByteLength(string dtype, long[] dimensions)
    {
        long bytes = dtype switch
        {
            "F32" or "I32" or "U32" => 4,
            "BF16" or "F16" or "I16" or "U16" => 2,
            "I64" or "U64" or "F64" => 8,
            "I8" or "U8" or "BOOL" or "F8_E4M3" => 1,
            _ => throw Invalid()
        };
        foreach (long axis in dimensions)
        {
            if (axis < 1 || bytes > long.MaxValue / axis) throw Invalid();
            bytes *= axis;
        }
        return bytes;
    }
}
