using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    public static bool IsGradientList(LibrarySchema schema) =>
        schema is { Name: "gradient", Mutable: false, Outputs: [{ Type: "List[Tensor]", List: true }] };

    public static int GradientListLength(LibrarySchema schema, AtenArguments arguments, int inputs)
    {
        if (!IsGradientList(schema)) throw Invalid();
        arguments.Validate(schema);
        int count = arguments.Axes("dim").Length;
        if (count is < 1 or > 8) throw Unsupported();
        if (inputs != (schema.Inputs.Length == 1 ? 1 : count + 1)) throw Invalid();
        if (arguments.Get("spacing") is AtenIntegers steps && steps.Values.Length != count) throw Invalid();
        return count;
    }

    private static AtenBinding GradientElement(LibrarySchema schema, IReadOnlyList<TensorSpec> inputs,
        AtenArguments arguments, int port, int count)
    {
        if (count != GradientListLength(schema, arguments, inputs.Count) || (uint)port >= count) throw Invalid();
        if (inputs.Any(t => t.Type != ScalarType.Float32)) throw Unsupported();
        int rank = inputs[0].Dimensions.Length;
        var axes = new TensorSequence<long>([.. arguments.Axes("dim")]);
        long order = arguments.Integer("edge_order", 1);
        if (order is not (1 or 2)) throw Invalid();
        bool coordinates = schema.Inputs.Length == 2;
        int seen = 0;
        AtenBinding? selected = null;
        for (int i = 0; i < count; ++i)
        {
            long raw = axes.At(i);
            if (raw < -rank || raw >= rank) throw Invalid();
            int axis = (int)(raw < 0 ? raw + rank : raw);
            if ((seen & 1 << axis) != 0) throw Invalid();
            seen |= 1 << axis;
            float? spacing = coordinates ? null : arguments.Get("spacing") switch
            {
                null or AtenNone => 1,
                AtenIntegers values => FloatLiteral(new AtenInteger("spacing", values.Values[i])),
                var step => FloatLiteral(step)
            };
            var derivative = new FiniteDifference(axis, (int)order, spacing);
            int[] operands = coordinates ? [0, i + 1] : [0];
            TensorSpec output = RegionShapes.Infer(derivative, [.. operands.Select(slot => inputs[slot])]);
            if (i == port) selected = new(derivative, operands, [], output);
        }
        return selected ?? throw Invalid();
    }
}
