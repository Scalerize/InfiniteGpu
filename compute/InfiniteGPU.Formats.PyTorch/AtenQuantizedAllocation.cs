using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    public static bool IsQuantizedAllocation(LibrarySchema schema) => schema.Overload is "" or "out" &&
        schema.Name is "_empty_affine_quantized" or "_empty_per_channel_affine_quantized" or "empty_quantized";

    private static LibrarySchema? AllocationEquivalent(LibrarySchema mutation)
    {
        if (mutation.Overload != "out" || !mutation.WritesState ||
            mutation.Inputs is not [.., { Name: "out", Out: true, Type: "Tensor", Nullable: false,
                Alias: { Write: true, Before: ["a"], After: ["a"] } }] ||
            mutation.Outputs is not [{ Type: "Tensor", Alias: { Write: true, Before: ["a"], After: ["a"] } }] ||
            !ReferenceEquals(mutation, Resolve(mutation.Name, "out")) ||
            Resolve(mutation.Name, "") is not { WritesState: false } pure ||
            !mutation.Inputs.AsSpan(0, mutation.Inputs.Length - 1).SequenceEqual(pure.Inputs)) return null;
        return pure;
    }

    // A private buffer's logical shape and quantizer must exactly match the
    // adjacent writer. Neither an uninitialized code nor its padding is read.
    public static void ValidateQuantizedAllocation(LibrarySchema schema, AtenArguments args, int[] slots,
        AtenBinding writer, int[] operands, int inputCount, IReadOnlyList<TensorSpec> inputs, IReadOnlyList<byte[]> data)
    {
        if (!IsQuantizedAllocation(schema) || writer.Operation is not QuantizedTensorOperation op ||
            op.Function is not (AffineFunction.Quantize or AffineFunction.ChannelQuantize) ||
            !writer.Result.IsAffineQuantized || args.Get("size") is not AtenIntegers shape ||
            !shape.Values.AsSpan().SequenceEqual(writer.Result.Dimensions.AsSpan()) ||
            slots.Length != schema.Inputs.Length || args.Flag("pin_memory") ||
            args.Get("memory_format") is not (null or AtenNone) ||
            args.Get("device") is not (null or AtenNone) || args.Get("layout") is not (null or AtenNone))
            throw Unsupported();
        args.Validate(schema);
        // An out call derives dtype from the destination. Its private creator
        // has already been checked against the exact subsequent writer.
        if (schema.WritesState) slots = slots[..^1];
        var type = args.Get("dtype");
        if (type is AtenType explicitType && explicitType.Value != writer.Result.Type) throw Unsupported();
        if (schema.Name == "empty_quantized")
        {
            if (slots is not [var template] || (uint)template >= inputCount || inputCount > inputs.Count ||
                inputCount > data.Count || !inputs[template].IsAffineQuantized || operands.Length != 1 ||
                inputs[template].Type != writer.Result.Type || inputs[template].ChannelAxis != null ||
                op.Function != AffineFunction.Quantize) throw Unsupported();
            var parameters = AffineParameters.Read(data[template], op.Signed);
            if (parameters.Scale != op.Scale || parameters.ZeroPoint != op.ZeroPoint) throw Unsupported();
            return;
        }

        if (!schema.WritesState && type is not AtenType) throw Unsupported();
        if (schema.Name == "_empty_per_channel_affine_quantized")
        {
            if (op.Function != AffineFunction.ChannelQuantize || operands.Length != 3 ||
                !slots.AsSpan().SequenceEqual(operands.AsSpan(1)) || args.Integer("axis") != op.ChannelAxis)
                throw Unsupported();
            return;
        }
        if (op.Function != AffineFunction.Quantize || operands.Length != 1 ||
            args.Number("scale", 1) != op.Scale || args.Integer("zero_point") != op.ZeroPoint)
            throw Unsupported();
    }
}
