using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    public static bool IsScaleList(LibrarySchema schema) =>
        schema.Name is "_amp_foreach_non_finite_check_and_unscale" or "_amp_foreach_non_finite_check_and_unscale_";

    public static bool IsScaleUpdate(LibrarySchema schema) =>
        schema.Name is "_amp_update_scale" or "_amp_update_scale_";

    public static bool IsScaling(LibrarySchema schema) => IsScaleList(schema) || IsScaleUpdate(schema);

    private static LibrarySchema? ScalingPure(LibrarySchema schema)
    {
        if (!IsScaling(schema) || !ReferenceEquals(schema, Resolve(schema.Name, schema.Overload))) return null;
        bool list = IsScaleList(schema);
        bool output = schema.Overload == "out";
        var pure = Resolve(schema.Name.TrimEnd('_'), "");
        if (pure == null || pure.WritesState || pure.Outputs.Length != 2 || pure.Outputs[0].List != list ||
            pure.Outputs[1].List || !schema.Attributes.SequenceEqual(pure.Attributes) ||
            schema.Inputs.Length != (output ? 4 : 3) || schema.Inputs[0].List != list ||
            schema.Outputs.Length != (schema.WritesState ? list ? 0 : 1 : 2) ||
            output && (schema.Inputs[^1] is not { Name: "out", Out: true, Alias.Write: true } ||
                schema.Inputs[^1].List != list)) return null;
        for (int i = 0; i < 3; ++i)
        {
            var a = schema.Inputs[i];
            var b = pure.Inputs[i];
            if (a.Name != b.Name || a.Type != b.Type || a.List != b.List || a.Nullable || a.Out ||
                (a.Alias?.Write == true) != (schema.WritesState && i < 2 && (!output || i == 1)))
                return null;
        }
        return pure;
    }

    // One result per gradient, followed by a single scalar overflow flag.
    public static int ScalePorts(LibrarySchema schema, int slots)
    {
        bool output = schema.Overload == "out";
        if (!IsScaleList(schema)) return slots == (output ? 4 : 3) ? 2 : 0;
        int n = (slots - 2) / (output ? 2 : 1);
        return n is >= 1 and <= 62 && (!output || n * 2 + 2 == slots) ? n + 1 : 0;
    }

    private static AtenBinding BindScale(LibrarySchema schema, IReadOnlyList<TensorSpec> inputs,
        AtenArguments args, int port)
    {
        int count = ScalePorts(schema, inputs.Count);
        if ((uint)port >= count || schema.WritesState) throw Invalid();
        GradientScale stage;
        int[] operands;
        if (IsScaleList(schema))
        {
            bool overflow = port == count - 1;
            stage = new(overflow ? GradientScaleStage.Overflow : GradientScaleStage.Unscale);
            operands = overflow ? [.. Enumerable.Range(0, count)] : [port,count];
        }
        else
        {
            long interval = args.Integer("growth_interval", 0);
            if (interval is < 1 or > int.MaxValue) throw Invalid();
            stage = new(port == 0 ? GradientScaleStage.Adjust : GradientScaleStage.Counter,
                FloatLiteral(args.Get("scale_growth_factor")), FloatLiteral(args.Get("scale_backoff_factor")), (int)interval);
            operands = [0,1,2];
        }
        return new(stage, operands, [], RegionShapes.Infer(stage, [.. operands.Select(i => inputs[i])]));
    }
}
