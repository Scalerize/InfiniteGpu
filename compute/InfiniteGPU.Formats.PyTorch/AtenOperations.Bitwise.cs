using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using static InfiniteGPU.Compute.Operators.OperationKind;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    private static string FunctionalName(string name) => name switch
    {
        "__ilshift__" => "__lshift__",
        "__irshift__" => "__rshift__",
        "__iand__" => "__and__",
        "__ior__" => "__or__",
        "__ixor__" => "__xor__",
        _ => name[..^1]
    };

    public static bool IsBitwise(LibrarySchema schema) => schema.Name.StartsWith("bitwise_", StringComparison.Ordinal) ||
        schema.Name is "__lshift__" or "__rshift__" or "__ilshift__" or "__irshift__" or
            "__and__" or "__or__" or "__xor__" or "__iand__" or "__ior__" or "__ixor__";

    private static AtenBinding BindBits(LibrarySchema schema, OperationKind kind, IReadOnlyList<TensorSpec> inputs,
        AtenArguments arguments)
    {
        if (inputs.Any(t => t.Type != ScalarType.Int64)) throw Unsupported();
        var op = kind switch
        {
            Not => new BitTransform(BitwiseNot),
            And => new BitTransform(BitwiseAnd),
            Or => new BitTransform(BitwiseOr),
            Xor => new BitTransform(BitwiseXor),
            BitShift => new BitTransform(BitShift, schema.Name is "bitwise_right_shift" or "__rshift__", arithmetic: true),
            _ => throw Unsupported()
        };
        if (schema.Attributes.Length == 0)
        {
            var tensors = inputs.ToArray();
            return new(op, [.. Enumerable.Range(0, inputs.Count)], [], RegionShapes.Infer(op, tensors));
        }

        if (inputs.Count != 1 || schema.Attributes is not [{ Position: 0 or 1 } attr]) throw Unsupported();
        long value = arguments.Get(attr.Name) switch
        {
            AtenInteger integer => integer.Value,
            AtenFlag flag => flag.Value ? 1 : 0,
            _ => throw Unsupported()
        };
        var literal = new AtenLiteral(ScalarType.Int64, BitConverter.GetBytes(value));
        var scalar = new TensorSpec(ScalarType.Int64, []);
        bool first = attr.Position == 0;
        var output = RegionShapes.Infer(op, first ? [scalar, inputs[0]] : [inputs[0], scalar]);
        return new(op, first ? [1, 0] : [0, 1], [literal], output);
    }
}
