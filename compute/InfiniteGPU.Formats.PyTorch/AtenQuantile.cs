using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    private static AtenBinding BindQuantile(LibrarySchema schema, IReadOnlyList<TensorSpec> inputs,
        AtenArguments arguments)
    {
        if (schema.Name is "median" or "nanmedian")
        {
            if (inputs.Count != 1) throw Invalid();
            var median = new TensorQuantile(null, false, schema.Name == "nanmedian", QuantileInterpolation.Lower);
            return new(median, [0, 1], [new(ScalarType.Float32, BitConverter.GetBytes(.5f))],
                RegionShapes.Infer(median, [inputs[0], new(ScalarType.Float32, [])]));
        }
        var interpolation = arguments.Get("interpolation") switch
        {
            null or AtenText { Value: "linear" } => QuantileInterpolation.Linear,
            AtenText { Value: "lower" } => QuantileInterpolation.Lower,
            AtenText { Value: "higher" } => QuantileInterpolation.Higher,
            AtenText { Value: "nearest" } => QuantileInterpolation.Nearest,
            AtenText { Value: "midpoint" } => QuantileInterpolation.Midpoint,
            _ => throw Invalid()
        };
        var op = new TensorQuantile((arguments.Get("dim") as AtenInteger)?.Value,
            arguments.Flag("keepdim"), schema.Name == "nanquantile", interpolation);
        bool scalar = schema.Overload == "scalar";
        if (inputs.Count != (scalar ? 1 : 2)) throw Invalid();
        if (!scalar) return new(op, [0, 1], [], RegionShapes.Infer(op, [inputs[0], inputs[1]]));
        double p = arguments.Number("q", double.NaN);
        if (p is not (>= 0 and <= 1)) throw Invalid();
        return new(op, [0, 1], [new(ScalarType.Float32, BitConverter.GetBytes((float)p))],
            RegionShapes.Infer(op, [inputs[0], new(ScalarType.Float32, [])]));
    }
}
