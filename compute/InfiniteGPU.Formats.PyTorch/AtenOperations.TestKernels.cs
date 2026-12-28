using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    // These are public entries in the pinned ATen schema, including the dispatch and
    // serialization diagnostics. They all lower to existing, format-independent operations.
    public static bool IsDiagnostic(LibrarySchema schema) => schema.Name == "_foobar" ||
        schema.Name.StartsWith("_test_", StringComparison.Ordinal);

    public static AtenBinding BindCheckedTensor(LibrarySchema schema, TensorSpec input, ReadOnlySpan<byte> predicate)
    {
        if (schema.Name != "_test_check_tensor" || Kind(schema) != OperationKind.Identity ||
            input.Type != ScalarType.Bool || input.Bytes != predicate.Length || predicate.ContainsAnyExcept((byte)1))
            throw new InvalidDataException("A tensor assertion failed.");
        return new(new TensorOperation(OperationKind.Identity), [0], [], input);
    }

    private static AtenBinding BindDiagnostic(LibrarySchema schema, IReadOnlyList<TensorSpec> inputs,
        AtenArguments attributes, bool internalView)
    {
        if (inputs.Count != schema.Inputs.Length || inputs.Any(x => x.VariableAxis.HasValue || x.IsAffineQuantized))
            throw Unsupported();
        var input = inputs[0];
        if (!internalView && MayAliasInput(schema) &&
            (!schema.Name.StartsWith("_test_optional_", StringComparison.Ordinal) || attributes.Get("addends") is AtenNone))
            throw Unsupported();

        const string sentinel = "\"'\\";
        switch (schema.Name)
        {
            case "_test_check_tensor":
                // Requires an actual, checked predicate on the sender.
                throw Unsupported();
            case "_test_ambiguous_defaults":
                long expected = schema.Overload == "a" ? 1 : 2;
                if (attributes.Integer("a", expected) != expected || (expected == 1
                        ? attributes.Integer("b", 1) != 1
                        : attributes.Get("b") is not (null or AtenText { Value: "2" }))) throw Invalid();
                var constant = TensorLiteral.Integers([], [expected]);
                return new(constant, [0], [], RegionShapes.Infer(constant, [input]));
            case "_test_string_default":
                if (attributes.Values.Any(arg => arg is not AtenText { Value: sentinel })) throw Invalid();
                break;
            case "_test_parallel_materialize":
                if (attributes.Integer("num_parallel") is < 1 or > 1024) throw Invalid();
                break;
            case "_test_autograd_multiple_dispatch_view" or "_test_autograd_multiple_dispatch_view_copy":
                if (input.Type != ScalarType.Float32) throw Unsupported();
                var flat = new ShapeTransform(OperationKind.Reshape, [-1]);
                return new(flat, [0], [], RegionShapes.Infer(flat, [input]));
            case "_test_serialization_subcmul":
                if (inputs.Any(t => t.Type != ScalarType.Float32)) throw Unsupported();
                float scale = FloatLiteral(attributes.Get("alpha") ?? new AtenInteger("alpha", 1));
                if (scale == 1)
                {
                    var difference = new TensorOperation(OperationKind.Sub);
                    return new(difference, [0, 1], [], RegionShapes.Infer(difference, [.. inputs]));
                }
                var subtract = new ScaledAddition(OperationKind.AddCMul, -scale);
                return new(subtract, [0, 1, 2], [new(ScalarType.Float32, BitConverter.GetBytes(1f))],
                    RegionShapes.Infer(subtract, [.. inputs, new(ScalarType.Float32, [])]));
            case "_test_optional_intlist" or "_test_optional_filled_intlist" or "_test_optional_floatlist":
                if (attributes.Get("addends") is AtenNone) break;
                if (input.Dimensions is not [var dimension] || dimension is < 1 or > 32) throw Invalid();
                var data = Addends(schema.Name, attributes.Get("addends"), input.Type, (int)dimension);
                return new(new TensorOperation(OperationKind.Add), [0, 1], [new(input.Type, data, (int)dimension)], input);
            case "_foobar" or "_test_functorch_fallback" or "_test_autograd_multiple_dispatch" or "_test_warn_in_autograd":
                break;
            default:
                throw Unsupported();
        }
        if (input.Type is not (ScalarType.Float32 or ScalarType.Bool or ScalarType.Int32 or ScalarType.Int64))
            throw Unsupported();
        return new(new TensorOperation(OperationKind.Identity), [0], [], input);
    }

    private static byte[] Addends(string name, AtenArgument? argument, ScalarType type, int count)
    {
        if (name == "_test_optional_floatlist")
        {
            if (type != ScalarType.Float32 || argument is not AtenFloats values || values.Values.Length != count)
                throw Invalid();
            return MemoryMarshal.AsBytes(values.Values.AsSpan()).ToArray();
        }
        if (type != ScalarType.Int32 || argument is not AtenIntegers addends || addends.Values.Length != count ||
            name == "_test_optional_filled_intlist" && count != 2) throw Invalid();
        var result = new byte[sizeof(int) * count];
        var integers = MemoryMarshal.Cast<byte, int>(result.AsSpan());
        for (int i = 0; i < count; ++i) integers[i] = checked((int)addends.Values[i]);
        return result;
    }
}
