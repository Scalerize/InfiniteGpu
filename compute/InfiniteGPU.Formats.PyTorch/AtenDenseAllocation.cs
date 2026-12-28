using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    public static bool IsDenseAllocation(LibrarySchema schema) => schema.Name switch
    {
        "empty" => schema.Overload is "memory_format" or "out",
        "empty_like" or "new_empty" or "empty_permuted" or "empty_strided" or "new_empty_strided" =>
            schema.Overload is "" or "out",
        _ => false
    };

    private static LibrarySchema? DenseAllocationEquivalent(LibrarySchema mutation)
    {
        if (mutation.Overload != "out" || !mutation.WritesState ||
            mutation.Inputs is not [.., { Name: "out", Out: true, Type: "Tensor", Nullable: false,
                Alias: { Write: true, Before: ["a"], After: ["a"] } }] ||
            mutation.Outputs is not [{ Type: "Tensor", Alias: { Write: true, Before: ["a"], After: ["a"] } }] ||
            !ReferenceEquals(mutation, Resolve(mutation.Name, "out")) ||
            Resolve(mutation.Name, mutation.Name == "empty" ? "memory_format" : "") is not { WritesState: false } pure ||
            !mutation.Inputs.AsSpan(0, mutation.Inputs.Length - 1).SequenceEqual(pure.Inputs)) return null;
        return pure;
    }

    // Only the writer's dense payload survives compaction. No buffer is
    // exposed as a zero, returned uninitialized or inspected to infer a type.
    public static void ValidateDenseAllocation(LibrarySchema schema, AtenArguments args, int[] slots,
        TensorSpec result, int inputCount, IReadOnlyList<TensorSpec> shapes)
    {
        args.Validate(schema);
        if (!IsDenseAllocation(schema) || result.Type != ScalarType.Float32 ||
            slots.Length != schema.Inputs.Length || args.Flag("pin_memory") ||
            args.Get("memory_format") is not (null or AtenNone) ||
            args.Get("device") is not (null or AtenNone) || args.Get("layout") is not (null or AtenNone) ||
            args.Get("dtype") is not (null or AtenNone or AtenType { Value: ScalarType.Float32 }))
            throw Unsupported();
        var dimensions = result.Dimensions.AsSpan();
        if (schema.WritesState)
        {
            if (slots is not [.., var destination] || destination != shapes.Count - 1 ||
                shapes[destination].Type != result.Type ||
                !shapes[destination].Dimensions.AsSpan().SequenceEqual(dimensions)) throw Unsupported();
            slots = slots[..^1];
        }
        if (slots.Length > 0 && (slots is not [var template] || (uint)template >= inputCount ||
            shapes[template].Type != result.Type || schema.Name == "empty_like" &&
            !shapes[template].Dimensions.AsSpan().SequenceEqual(dimensions))) throw Unsupported();
        if (schema.Name != "empty_like" && (args.Get("size") is not AtenIntegers sizes ||
            !sizes.Values.AsSpan().SequenceEqual(dimensions))) throw Unsupported();

        if (schema.Name == "empty_permuted")
        {
            if (args.Get("physical_layout") is not AtenIntegers order || order.Values.Length != dimensions.Length)
                throw Unsupported();
            for (int i = 0; i < order.Values.Length; ++i)
                if (order.Values[i] != i) throw Unsupported();
        }
        if (schema.Name is "empty_strided" or "new_empty_strided")
        {
            if (args.Get("stride") is not AtenIntegers strides || strides.Values.Length != dimensions.Length)
                throw Unsupported();
            long expected = 1;
            for (int i = dimensions.Length - 1; i >= 0; --i)
            {
                if (strides.Values[i] != expected) throw Unsupported();
                expected = checked(expected * dimensions[i]);
            }
        }
    }
}
