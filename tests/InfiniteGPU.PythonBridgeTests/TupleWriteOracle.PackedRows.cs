using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class TupleWriteOracle
{
    internal const int PackedCalls = 6;
    internal const int PackedWrites = 1;

    private static Sample PackedCase(LibrarySchema schema)
    {
        var lengths = I([3], 4, 2, 1);
        var sizes = I([4], 3, 2, 1, 1);
        var packed = F([7, 2], 1, 2, 9, 10, 17, 18, 3, 4, 11, 12, 5, 6, 7, 8);
        var batches = F([3, 4, 2], [.. Enumerable.Range(1, 24).Select(i => (float)i)]);
        var first = new AtenFlag("batch_first", false);
        return schema.Name switch
        {
            "_pack_sequence" => new([packed, sizes, I([3], 1, 2, 0), I([3], 2, 0, 1)],
                new(), [packed, sizes, I([3], 1, 2, 0), I([3], 2, 0, 1)]),
            "_pack_padded_sequence" => new([batches, lengths], new(new AtenFlag("batch_first", true)), [packed, sizes]),
            "_pad_packed_sequence" => new([packed, sizes], new(first, new AtenNumber("padding_value", -1.5),
                new AtenInteger("total_length", 5)), [Padded(-1.5f), lengths]),
            "_pack_padded_sequence_backward" => new([packed, sizes],
                new(new AtenIntegers("input_size", [5, 3, 2]), first), [Padded(0)]),
            "_rowwise_prune" => new([packed, new(FxElementType.Bool, [7], [0, 1, 1, 0, 0, 1, 0])],
                new(new AtenType("compressed_indices_dtype", ScalarType.Int64)),
                [F([3, 2], 9, 10, 17, 18, 5, 6), I([7], -1, 0, 1, -1, -1, 2, -1)]),
            _ => throw new InvalidDataException("Unknown packed rows contract.")
        };

        static FxTensor Padded(float p) => F([5, 3, 2],
            1, 2, 9, 10, 17, 18, 3, 4, 11, 12, p, p, 5, 6, p, p, p, p, 7, 8, p, p, p, p, p, p, p, p, p, p);
    }
}
