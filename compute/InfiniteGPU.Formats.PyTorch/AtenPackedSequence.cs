using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    public static bool IsPackedSequence(LibrarySchema schema) =>
        schema.Name is "_pack_sequence" or "_pack_padded_sequence" or "_pack_padded_sequence_backward" or
            "_pad_packed_sequence" or "_rowwise_prune";

    public static AtenBinding BindPackedSequence(LibrarySchema schema, TensorSpec[] inputs, AtenArguments args,
        int output, ReadOnlySpan<byte> control, CancellationToken token)
    {
        if (schema.WritesState || Kind(schema) != OperationKind.LinearAlgebra || inputs.Length != 2 ||
            (uint)output >= schema.Outputs.Length || inputs[1].Bytes != control.Length ||
            inputs[1].Dimensions.Length != 1 || inputs[1].Type !=
                (schema.Name == "_rowwise_prune" ? ScalarType.Bool : ScalarType.Int64)) throw Unsupported();
        args.Validate(schema);
        bool first = args.Flag("batch_first");
        // The inverse in batch-first order returns a transposed view.
        if (first && schema.Name != "_pack_padded_sequence") throw Unsupported();
        var action = schema.Name switch
        {
            "_pack_padded_sequence" => output == 0 ? PackedAction.Data : PackedAction.BatchSizes,
            "_pack_padded_sequence_backward" => PackedAction.Gradient,
            "_pad_packed_sequence" => output == 0 ? PackedAction.Padded : PackedAction.Lengths,
            "_rowwise_prune" when args.Get("compressed_indices_dtype") is AtenType { Value: ScalarType.Int64 }
                => output == 0 ? PackedAction.Prune : PackedAction.RowMap,
            _ => throw Unsupported()
        };
        long time = args.Integer("total_length");
        if (action == PackedAction.Gradient)
        {
            if (args.Axes("input_size") is not [var extent, _, _] || extent < 1) throw Unsupported();
            time = extent;
        }
        if (time is < int.MinValue or > int.MaxValue) throw Unsupported();
        float padding = action == PackedAction.Padded ? (float)args.Number("padding_value", 0) : 0;
        var operation = PackedRows.Describe(action, inputs[0], control, first, (int)time, padding, token);
        var result = RegionShapes.Infer(operation, inputs);
        if (action == PackedAction.Gradient &&
            !result.Dimensions.AsSpan().SequenceEqual(args.Axes("input_size"))) throw Unsupported();
        return new(operation, [0, 1], [], result);
    }
}
