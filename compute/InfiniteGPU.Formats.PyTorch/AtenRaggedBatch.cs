using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    public static bool IsBatchSource(LibrarySchema schema) => schema.Name is
        "_nested_from_padded" or "_nested_tensor_from_mask" or "_nested_tensor_from_tensor_list" or
        "_nested_view_from_buffer" or "_nested_view_from_buffer_copy";

    public static bool IsBatchTransform(LibrarySchema schema) => schema.Name is
        "_nested_from_padded_and_nested_example" or "_nested_select_backward" or "_nested_sum_backward";

    public static bool IsBatchMetadata(LibrarySchema schema) => schema.Name is
        "_nested_tensor_size" or "_nested_tensor_strides" or "_nested_tensor_storage_offsets";

    public static bool IsBatchProjection(LibrarySchema schema) =>
        IsBatchMetadata(schema) || schema.Name == "to_padded_tensor";

    public static bool IsJagged(LibrarySchema schema) => schema.Name is "_nested_get_jagged_dummy" or
        "_nested_view_from_jagged" or "_nested_view_from_jagged_copy" or "_nested_from_padded_tensor" or
        "_nested_get_lengths" or "_nested_get_offsets" or "_nested_get_values" or "_nested_get_values_copy";

    public static bool IsRagged(LibrarySchema schema) => IsJagged(schema) ||
        IsBatchSource(schema) || IsBatchTransform(schema) || IsBatchProjection(schema) ||
        schema.Name is "_nested_tensor_softmax_with_shape" or "nested_to_padded_tensor";

    public static bool OwnsBatchResult(LibrarySchema schema) => schema.Name is
        "_nested_from_padded" or "_nested_from_padded_and_nested_example" or "_nested_tensor_from_mask" or
        "_nested_tensor_from_tensor_list" or "_nested_view_from_buffer_copy" or "_nested_view_from_jagged_copy";

    public static AtenBinding BindBatch(LibrarySchema schema, RaggedBatch? producer, TensorSpec[] inputs,
        AtenArguments arguments)
    {
        if (Kind(schema) != OperationKind.LinearAlgebra || schema.WritesState || inputs is not { Length: > 0 and <= 64 } ||
            schema.Name != "_nested_tensor_from_tensor_list" && !IsJagged(schema) &&
                inputs.Length != schema.Inputs.Length)
            throw Unsupported();
        arguments.Validate(schema);
        if (arguments.Flag("fuse_transform_0213") || arguments.Flag("pin_memory") ||
            arguments.Get("layout") is not (null or AtenNone) || arguments.Get("device") is not (null or AtenNone) ||
            arguments.Get("dtype") is not (null or AtenNone or AtenType { Value: ScalarType.Float32 }))
            throw Unsupported();
        RaggedBatch op;
        var x = inputs[0];
        if (IsJagged(schema))
            op = BindJagged(schema, producer, inputs, arguments);
        else if (IsBatchSource(schema))
        {
            op = schema.Name switch
            {
                "_nested_from_padded" or "_nested_tensor_from_mask" when x.Dimensions is [var batch, _, var width] =>
                    new(schema.Name == "_nested_from_padded" ? RaggedAction.Padded : RaggedAction.Masked,
                        checked((int)batch), checked((int)width), x.Bytes / sizeof(float)),
                "_nested_view_from_buffer" or "_nested_view_from_buffer_copy" when inputs[1].Dimensions is [var count, 2] =>
                    new(RaggedAction.Buffer, checked((int)count), 0, x.Bytes / sizeof(float)),
                "_nested_tensor_from_tensor_list" when x.Dimensions is [_, var columns] => new(RaggedAction.List,
                    inputs.Length, checked((int)columns), inputs.Sum(t => t.Bytes / sizeof(float))),
                _ => throw Unsupported()
            };
        }
        else
        {
            if (producer is not { Packed: true }) throw Unsupported();
            int batch = producer.Batch, width = producer.Width, capacity = producer.Capacity;
            op = schema.Name switch
            {
                "nested_to_padded_tensor" or "to_padded_tensor" when arguments.Get("output_size") is
                    AtenIntegers { Values: [var b, var height, var w] } && b == batch =>
                    new(RaggedAction.ToPadded, batch, checked((int)w), capacity, checked((int)height),
                        (float)arguments.Number("padding", 0)),
                "_nested_tensor_size" => new(RaggedAction.Sizes, batch, width, capacity),
                "_nested_tensor_strides" => new(RaggedAction.Strides, batch, width, capacity),
                "_nested_tensor_storage_offsets" => new(RaggedAction.Offsets, batch, width, capacity),
                "_nested_tensor_softmax_with_shape" => new(RaggedAction.Attention, batch, width, capacity),
                "_nested_from_padded_and_nested_example" when x.Dimensions is [_, _, var w] =>
                    new(RaggedAction.Example, batch, checked((int)w), capacity),
                "_nested_select_backward" when arguments.Integer("dim") is 0 or -3 =>
                    new(RaggedAction.SelectGradient, batch, width, capacity, index: checked((int)arguments.Integer("index"))),
                "_nested_sum_backward" when arguments.Get("dim") is AtenIntegers { Values: [2 or -1] } &&
                    arguments.Flag("keepdim") => new(RaggedAction.SumGradient, batch, width, capacity),
                _ => throw Unsupported()
            };
            if (!op.Consumes(producer)) throw Unsupported();
        }
        return new(op, [.. Enumerable.Range(0, inputs.Length)], [], RegionShapes.Infer(op, inputs));
    }

    // The logical axis is part of the jagged constructor. It cannot be
    // inferred from a dense payload or the dimensions of a private buffer.
    public static int JaggedAxis(LibrarySchema constructor, AtenArguments args)
    {
        if (constructor.Overload != "" || constructor.Name is not
            ("_nested_from_padded_tensor" or "_nested_view_from_jagged" or "_nested_view_from_jagged_copy") ||
            !ReferenceEquals(constructor, Resolve(constructor.Name, constructor.Overload))) throw Unsupported();
        args.Validate(constructor);
        long axis = args.Integer("ragged_idx", 1);
        return axis == 1 ? (int)axis : throw Unsupported();
    }

    // The ATen accessors return the cached tensors verbatim, not a reduction
    // over the offsets. Only their two dimensions may be read in FX.
    public static TensorPropertyValue JaggedCacheShape(LibrarySchema accessor, LibrarySchema constructor,
        AtenArguments args, int minimum, int maximum)
    {
        if (constructor.Name != "_nested_view_from_jagged" || JaggedAxis(constructor, args) != 1 ||
            minimum < 0 || maximum < minimum) throw Unsupported();
        int length = PropertyKind(accessor) switch
        {
            TensorProperty.CachedMinimumShape => minimum,
            TensorProperty.CachedMaximumShape => maximum,
            _ => throw Unsupported()
        };
        return new TensorPropertyValue([length, 0L]);
    }

    private static RaggedBatch BindJagged(LibrarySchema schema, RaggedBatch? producer, TensorSpec[] inputs,
        AtenArguments args)
    {
        if (schema.Name == "_nested_get_jagged_dummy" && inputs.Length == 1 &&
            inputs[0].Dimensions is [var count] && count >= 2)
            return new(RaggedAction.JaggedAnchor, checked((int)count - 1), 0, 1);
        if (producer is not { IsJagged: true, Packed: true }) throw Unsupported();
        int batch = producer.Batch;
        if (producer.Action == RaggedAction.JaggedAnchor)
        {
            _ = JaggedAxis(schema, args);
            if (schema.Name == "_nested_from_padded_tensor" && inputs.Length == 3 &&
                inputs[0].Dimensions is [_, _, var width] && args.Integer("sum_S") is > 0 and var total)
                return new(RaggedAction.JaggedPadded, batch, checked((int)width), checked((int)(width * total)));
            if (schema.Name is "_nested_view_from_jagged" or "_nested_view_from_jagged_copy" &&
                inputs.Length is 3 or 4 && inputs[0].Dimensions is [_, var features])
                return new(inputs.Length == 4 ? RaggedAction.JaggedLengthsView : RaggedAction.JaggedView,
                    batch, checked((int)features), inputs[0].Bytes / sizeof(float));
            throw Unsupported();
        }
        if (inputs.Length != 1) throw Unsupported();
        var action = schema.Name switch
        {
            "_nested_get_values" or "_nested_get_values_copy" => RaggedAction.JaggedValues,
            "_nested_get_offsets" => RaggedAction.JaggedOffsets,
            "_nested_get_lengths" when producer.Action == RaggedAction.JaggedLengthsView => RaggedAction.JaggedLengths,
            _ => throw Unsupported()
        };
        return new(action, batch, producer.Width, producer.Capacity);
    }
}
