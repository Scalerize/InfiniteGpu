using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using static InfiniteGPU.Compute.Operators.SparseIndexFunction;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    public static bool IsSparseIndex(LibrarySchema schema) => schema.Name is
        "_convert_indices_from_coo_to_csr" or "_convert_indices_from_csr_to_coo" or
        "_nested_compute_contiguous_strides_offsets" or "_jagged_to_padded_dense_forward" or
        "_padded_dense_to_jagged_forward";

    private static AtenBinding BindSparseIndex(LibrarySchema schema, IReadOnlyList<TensorSpec> inputs,
        AtenArguments arguments, int output)
    {
        SparseIndexTransform transform = schema.Name switch
        {
            "_convert_indices_from_coo_to_csr" => new(CompressRows, checked((int)arguments.Integer("size")),
                int32: arguments.Flag("out_int32")),
            "_convert_indices_from_csr_to_coo" => new(ExpandRows,
                int32: arguments.Flag("out_int32"), transpose: arguments.Flag("transpose")),
            "_nested_compute_contiguous_strides_offsets" => new(output == 0 ? Strides : Offsets),
            "_jagged_to_padded_dense_forward" when arguments.Get("max_lengths") is AtenIntegers { Values: [var max] } =>
                new(Pad, checked((int)max), padding: (float)arguments.Number("padding_value", 0)),
            "_padded_dense_to_jagged_forward" when arguments.Get("total_L") is AtenInteger total =>
                new(RemovePadding, checked((int)total.Value)),
            _ => throw Unsupported()
        };
        return new(transform, [.. Enumerable.Range(0, inputs.Count)], [], RegionShapes.Infer(transform, [.. inputs]));
    }
}
