using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    private static AtenBinding BindInsertion(LibrarySchema schema, IReadOnlyList<TensorSpec> inputs,
        AtenArguments arguments)
    {
        bool scalar = schema.Overload == "Scalar", bucket = schema.Name == "bucketize";
        // A sorter changes the coordinate system. It cannot be dropped from a call.
        if (arguments.Flag("out_int32") || inputs.Count != (scalar ? 1 : 2)) throw Unsupported();
        bool right = arguments.Get("side") switch
        {
            null or AtenNone => arguments.Flag("right"),
            AtenText { Value: "right" } => true,
            AtenText { Value: "left" } when !arguments.Flag("right") => false,
            _ => throw Invalid()
        };
        int bounds = bucket && !scalar ? 1 : 0;
        var sorted = inputs[bounds];
        if (bucket && sorted.Dimensions.Length != 1) throw Invalid();
        var op = new SortedInsertion(right);
        if (!scalar)
            return new(op, [bounds, 1 - bounds], [], RegionShapes.Infer(op, [sorted, inputs[1 - bounds]]));
        var raw = arguments.Get("self");
        byte[] value = sorted.Type switch
        {
            ScalarType.Int64 when raw is AtenInteger token => BitConverter.GetBytes(token.Value),
            ScalarType.Float32 => BitConverter.GetBytes(FloatLiteral(raw)),
            _ => throw Unsupported()
        };
        return new(op, [0, 1], [new(sorted.Type, value)], RegionShapes.Infer(op, [sorted, new(sorted.Type, [])]));
    }

    private static AtenBinding BindMembership(LibrarySchema schema, IReadOnlyList<TensorSpec> inputs,
        AtenArguments arguments)
    {
        if (arguments.Flag("assume_unique")) throw Unsupported();
        var op = new SetMembership(arguments.Flag("invert"));
        if (inputs.Count == 2)
            return new(op, [0, 1], [], RegionShapes.Infer(op, [inputs[0], inputs[1]]));
        bool first = schema.Overload == "Scalar_Tensor";
        var raw = arguments.Get(first ? "element" : "test_element");
        var type = inputs[0].Type;
        byte[] value = type switch
        {
            ScalarType.Int64 when raw is AtenInteger token => BitConverter.GetBytes(token.Value),
            ScalarType.Float32 => BitConverter.GetBytes(FloatLiteral(raw)),
            _ => throw Unsupported()
        };
        var scalar = new TensorSpec(type, []);
        var output = RegionShapes.Infer(op, first ? [scalar, inputs[0]] : [inputs[0], scalar]);
        return new(op, first ? [1, 0] : [0, 1], [new(type, value)], output);
    }
}
