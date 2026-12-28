using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    // One result per tensor. Scales and zero points are real tensor operands, read
    // at execution time, never promoted to attributes from example values.
    // The JIT Any overload boxes a list (or tuple). Only the homogeneous
    // tensor-list case is lowered. A boxed argument never enters a region.
    public static bool IsAnyDequantize(LibrarySchema schema) => schema is
        { Name: "dequantize", Overload: "any", Inputs.Length: 0, WritesState: false,
            Attributes: [{ Name: "tensors", Type: "Any" }], Outputs: [{ Type: "Any" }] };

    public static bool IsAffineList(LibrarySchema schema) => IsAnyDequantize(schema) ||
        (schema.Name, schema.Overload) is ("dequantize", "list" or "tensors" or "tensors_out")
            or ("quantize_per_tensor", "tensors" or "tensors_out") &&
        schema.Inputs is [{ List: true, Out: false }, ..] &&
        (schema.WritesState ? schema.Outputs.Length == 0 && schema.Inputs[^1] is { List: true, Out: true }
            : schema.Outputs is [{ Type: "List[Tensor]", List: true }]);

    public static int AffineListLength(LibrarySchema schema, int slots)
    {
        if (!IsAffineList(schema) || slots is < 1 or > 64) throw Invalid();
        int n = slots - (schema.Name == "quantize_per_tensor" ? 2 : 0);
        if (n <= 0 || schema.WritesState && (n & 1) != 0) throw Invalid();
        return schema.WritesState ? n / 2 : n;
    }

    private static LibrarySchema? PureAffineList(LibrarySchema mutation)
    {
        var pure = Resolve(mutation.Name, "tensors");
        return mutation.Overload == "tensors_out" && mutation.Inputs[^1] is
            { Name: "out", Out: true, List: true, Alias.Write: true } &&
            ReferenceEquals(mutation, Resolve(mutation.Name, mutation.Overload)) &&
            pure is { WritesState: false } && IsAffineList(pure) &&
            pure.Inputs.AsSpan().SequenceEqual(mutation.Inputs.AsSpan()[..^1]) &&
            pure.Attributes.SequenceEqual(mutation.Attributes) ? pure : null;
    }

    private static AtenBinding BindAffineList(LibrarySchema schema, IReadOnlyList<TensorSpec> inputs,
        AtenArguments arguments, int port, int count)
    {
        if (count != AffineListLength(schema, inputs.Count) || (uint)port >= count) throw Invalid();
        if (schema.Name == "dequantize")
        {
            var op = new QuantizedTensorOperation(AffineFunction.Dequantize, inputs[port].Type == ScalarType.Int8);
            return new(op, [port], [], RegionShapes.Infer(op, [inputs[port]]));
        }
        var operation = new QuantizedTensorOperation(AffineFunction.QuantizeWithInputs,
            arguments.Get("dtype") switch
            {
                AtenType { Value: ScalarType.Int8 } => true,
                AtenType { Value: ScalarType.UInt8 } => false,
                _ => throw Invalid()
            }, parameterIndex: port, parameterCount: count);
        return new(operation, [port, count, count + 1], [],
            RegionShapes.Infer(operation, [inputs[port], inputs[count], inputs[count + 1]]));
    }
}
