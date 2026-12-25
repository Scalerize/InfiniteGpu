namespace InfiniteGPU.Compute.Models;

internal sealed record TensorPart(long Start, long Length);
internal sealed record TensorSource(bool Kernel, TensorPart[]? Parts, long PreviousEnd)
{
    internal static long End(WeightSlice tensor) => tensor.SourceLayout?.Parts is { Length: > 0 } parts
        ? checked(parts[^1].Start + parts[^1].Length) : checked(tensor.Offset + tensor.Length);

    internal static void Validate(WeightSlice tensor, long bytes)
    {
        if (tensor.SourceLayout is not { } source || tensor.Offset < 1 || source.PreviousEnd is < -1 ||
            source.PreviousEnd > tensor.Offset || source.Parts is { } parts && parts.Any(part => part == null) ||
            tensor.Length != ByteLength(tensor.DType, tensor.Dimensions) || tensor.Dimensions.Length > 16 ||
            source.Kernel && tensor.Dimensions.Length < 2 || End(tensor) > bytes) throw Invalid();
        if (source.Parts == null) return;
        if (source.Parts.Length == 0 || source.Parts[0].Start != tensor.Offset) throw Invalid();
        long next = tensor.Offset, remaining = tensor.Length;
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
            "I8" or "U8" or "BOOL" => 1,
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
