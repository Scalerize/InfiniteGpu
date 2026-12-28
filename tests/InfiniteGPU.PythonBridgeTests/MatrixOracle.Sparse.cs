using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class MatrixOracle
{
    private static Sample SparseIndexExample(LibrarySchema schema)
    {
        static FxTensor Longs(int[] shape, params long[] values) =>
            new(FxElementType.Int64, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
        var row = Longs([6], 0, 0, 2, 2, 2, 3);
        var offsets = Longs([5], 0, 2, 2, 5, 6);
        var padded = F([3, 2, 2], 1, 2, 3, 4, -.5f, -.5f, -.5f, -.5f, 7, 8, 9, 10);
        return schema.Name switch
        {
            "_convert_indices_from_coo_to_csr" => new([row],
                new(new AtenInteger("size", 4), new AtenFlag("out_int32", true)), [I([5], 0, 2, 2, 5, 6)]),
            "_convert_indices_from_csr_to_coo" => new([offsets, Longs([6], 1, 3, 0, 1, 3, 0)],
                new(new AtenFlag("out_int32", false), new AtenFlag("transpose", true)),
                [Longs([2, 6], 1, 3, 0, 1, 3, 0, 0, 0, 2, 2, 2, 3)]),
            "_nested_compute_contiguous_strides_offsets" =>
                new([Longs([3, 2], 2, 3, 3, 1, 1, 2)], new(),
                    [Longs([3, 2], 3, 1, 1, 1, 2, 1), Longs([3], 0, 6, 9)]),
            "_jagged_to_padded_dense_forward" => new([F([5, 2], 1, 2, 3, 4, 5, 6, 7, 8, 9, 10),
                Longs([4], 0, 3, 3, 5)], new(new AtenIntegers("max_lengths", [2]), new AtenNumber("padding_value", -.5)),
                [padded]),
            "_padded_dense_to_jagged_forward" => new([padded, Longs([4], 0, 2, 2, 4)],
                new(new AtenInteger("total_L", 4)), [F([4, 2], 1, 2, 3, 4, 7, 8, 9, 10)]),
            _ => throw new InvalidDataException("Unknown sparse index contract.")
        };
    }
}
